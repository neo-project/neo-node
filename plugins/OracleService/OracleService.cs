// Copyright (C) 2015-2026 The Neo Project.
//
// OracleService.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Akka.Actor;
using Akka.Util.Internal;
using Neo.ConsoleService;
using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.Json;
using Neo.Ledger;
using Neo.Network.P2P;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.OracleService.Protocols;
using Neo.Plugins.RpcServer;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Manifest;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using Serilog;
using System.Collections.Concurrent;
using System.Text;

namespace Neo.Plugins.OracleService;

public sealed class OracleService : Plugin
{
    internal const int SignatureLength = 64;
    private const int RefreshIntervalMilliSeconds = 1000 * 60 * 3;

    private static readonly HttpClient httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
        MaxResponseContentBufferSize = ushort.MaxValue
    };

    private Wallet wallet;
    private readonly ConcurrentDictionary<ulong, OracleTask> pendingQueue = new();
    internal readonly ConcurrentDictionary<ulong, DateTime> finishedCache = new();
    private readonly ConcurrentDictionary<ulong, OracleRetryState> deferredRequests = new();
    private Timer timer;
    internal CancellationTokenSource cancelSource = new();
    internal OracleStatus status = OracleStatus.Unstarted;
    internal Task processingTask;
    private readonly Lock lifecycleLock = new();
    private IWalletProvider walletProvider;
    private int counter;
    internal NeoSystem _system;

    internal readonly Dictionary<string, IOracleProtocol> protocols = new();

    public override string Description => "Built-in oracle plugin";

    protected override UnhandledExceptionPolicy ExceptionPolicy => OracleSettings.Default.ExceptionPolicy;

    public override string ConfigFile => System.IO.Path.Combine(RootPath, "OracleService.json");

    internal static ILogger PluginLogger { get; private set; }

    public OracleService()
    {
        Blockchain.Committing += Blockchain_Committing_Handler;
    }

    protected override void Configure()
    {
        OracleSettings.Load(GetConfiguration());
        foreach (var (_, p) in protocols)
            p.Configure();
    }

    protected override void OnSystemLoaded(NeoSystem system)
    {
        _system = system;
        _system.ServiceAdded += NeoSystem_ServiceAdded_Handler;
        RpcServerPlugin.RegisterMethods(this, system.Settings.Network);
        PluginLogger ??= Logs.GetLogger($"Plugin_{Name}");
    }


    void NeoSystem_ServiceAdded_Handler(object sender, object service)
    {
        if (service is IWalletProvider)
        {
            walletProvider = service as IWalletProvider;
            _system.ServiceAdded -= NeoSystem_ServiceAdded_Handler;
            if (OracleSettings.Default.AutoStart)
            {
                walletProvider.WalletChanged += IWalletProvider_WalletChanged_Handler;
            }
        }
    }

    void IWalletProvider_WalletChanged_Handler(object sender, Wallet wallet)
    {
        walletProvider.WalletChanged -= IWalletProvider_WalletChanged_Handler;
        Start(wallet);
    }

    public override void Dispose()
    {
        Blockchain.Committing -= Blockchain_Committing_Handler;
        OnStop();
        while (status != OracleStatus.Stopped)
            Thread.Sleep(100);
        DisposeProtocols();
        base.Dispose();
    }

    [ConsoleCommand("start oracle", Category = "Oracle", Description = "Start oracle service")]
    private void OnStart()
    {
        Start(walletProvider?.GetWallet());
    }

    public Task Start(Wallet wallet)
    {
        lock (lifecycleLock)
        {
            if (status == OracleStatus.Running || status == OracleStatus.Stopping)
                return processingTask ?? Task.CompletedTask;

            if (wallet is null)
            {
                ConsoleHelper.Warning("Please open wallet first!");
                this.wallet = null;
                return Task.CompletedTask;
            }

            if (!CheckOracleAvailable(_system.StoreView, out ECPoint[] oracles))
            {
                ConsoleHelper.Warning("The oracle service is unavailable");
                return Task.CompletedTask;
            }
            if (!CheckOracleAccount(wallet, oracles))
            {
                ConsoleHelper.Warning("There is no oracle account in wallet");
                return Task.CompletedTask;
            }

            ResetCancellationSource();
            DisposeProtocols();
            this.wallet = wallet;
            protocols["https"] = new OracleHttpsProtocol();
            protocols["neofs"] = new OracleNeoFSProtocol(wallet, oracles);
            status = OracleStatus.Running;
            timer = new Timer(OnTimer, null, RefreshIntervalMilliSeconds, Timeout.Infinite);
            ConsoleHelper.Info($"Oracle started");
            processingTask = ProcessRequestsAsync(cancelSource.Token);
            return processingTask;
        }
    }

    private void ResetCancellationSource()
    {
        if (cancelSource.IsCancellationRequested)
        {
            cancelSource.Dispose();
            cancelSource = new CancellationTokenSource();
        }
    }

    private void DisposeProtocols()
    {
        foreach (var protocol in protocols.Values)
            protocol.Dispose();
        protocols.Clear();
    }

    [ConsoleCommand("stop oracle", Category = "Oracle", Description = "Stop oracle service")]
    internal void OnStop()
    {
        lock (lifecycleLock)
        {
            if (status == OracleStatus.Stopped)
                return;

            if (status == OracleStatus.Unstarted)
                status = OracleStatus.Stopped;
            else if (status == OracleStatus.Running)
                status = OracleStatus.Stopping;

            cancelSource.Cancel();
            if (timer != null)
            {
                timer.Dispose();
                timer = null;
            }
        }
    }

    [ConsoleCommand("oracle status", Category = "Oracle", Description = "Show oracle status")]
    private void OnShow()
    {
        ConsoleHelper.Info($"Oracle status: ", $"{status}");
    }

    void Blockchain_Committing_Handler(NeoSystem system, Block block, DataCache snapshot,
        IReadOnlyList<Blockchain.ApplicationExecuted> applicationExecutedList)
    {
        if (OracleSettings.Default.AutoStart && status == OracleStatus.Unstarted)
        {
            OnStart();
        }
        if (status != OracleStatus.Running) return;
        if (!CheckOracleAvailable(snapshot, out ECPoint[] oracles) || !CheckOracleAccount(wallet, oracles))
            OnStop();
    }

    private async void OnTimer(object state)
    {
        var cancellation = cancelSource.Token;
        try
        {
            List<ulong> outOfDate = new();
            List<Task> tasks = new();
            foreach (var (id, task) in pendingQueue)
            {
                var span = TimeProvider.Current.UtcNow - task.Timestamp;
                if (span > OracleSettings.Default.MaxTaskTimeout)
                {
                    outOfDate.Add(id);
                    continue;
                }

                if (span > TimeSpan.FromMilliseconds(RefreshIntervalMilliSeconds))
                {
                    foreach (var (key, sign) in CollectRefreshSignatures(wallet, task.BackupSigns))
                        tasks.Add(SendResponseSignatureAsync(id, sign, key));
                }
            }

            await Task.WhenAll(tasks);

            foreach (ulong requestId in outOfDate)
                pendingQueue.TryRemove(requestId, out _);
            foreach (var (key, value) in finishedCache)
                if (TimeProvider.Current.UtcNow - value > TimeSpan.FromDays(3))
                    finishedCache.TryRemove(key, out _);
        }
        catch (Exception ex)
        {
            PluginLogger?.Error(ex, "Error in timer: {ErrorMessage}", ex.Message);
        }
        finally
        {
            if (!cancellation.IsCancellationRequested)
                timer?.Change(RefreshIntervalMilliSeconds, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Submit oracle response
    /// </summary>
    /// <param name="oraclePubkey">Oracle public key, base64-encoded if access from json-rpc</param>
    /// <param name="requestId">Request id</param>
    /// <param name="txSign">Transaction signature, base64-encoded if access from json-rpc</param>
    /// <param name="msgSign">Message signature, base64-encoded if access from json-rpc</param>
    /// <returns>JObject</returns>
    [RpcMethod]
    public JObject SubmitOracleResponse(byte[] oraclePubkey, ulong requestId, byte[] txSign, byte[] msgSign)
    {
        status.Equals(OracleStatus.Running).True_Or(RpcError.OracleDisabled);
        if (txSign?.Length != SignatureLength)
            throw new RpcException(RpcErrorFactory.InvalidSignature($"Oracle response transaction signature must be {SignatureLength} bytes."));
        if (msgSign?.Length != SignatureLength)
            throw new RpcException(RpcErrorFactory.InvalidSignature($"Oracle response message signature must be {SignatureLength} bytes."));

        var oraclePub = ECPoint.DecodePoint(oraclePubkey, ECCurve.Secp256r1);
        finishedCache.ContainsKey(requestId).False_Or(RpcError.OracleRequestFinished);

        using (var snapshot = _system.GetSnapshotCache())
        {
            var height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
            var oracles = NativeContract.RoleManagement.GetDesignatedByRole(snapshot, Role.Oracle, height);

            // Check if the oracle is designated
            oracles.Any(p => p.Equals(oraclePub)).True_Or(RpcErrorFactory.OracleNotDesignatedNode(oraclePub));

            // Check if the request exists
            NativeContract.Oracle.GetRequest(snapshot, requestId).NotNull_Or(RpcError.OracleRequestNotFound);

            // Check if the transaction signature is valid
            byte[] data = [.. oraclePub.ToArray(), .. BitConverter.GetBytes(requestId), .. txSign];
            Crypto.VerifySignature(data, msgSign, oraclePub)
                .True_Or(RpcErrorFactory.InvalidSignature($"Invalid oracle response transaction signature from '{oraclePub}'."));
            AddResponseTxSign(snapshot, requestId, oraclePub, txSign);
        }
        return new JObject();
    }

    private async Task SendContentAsync(Uri url, string content)
    {
        try
        {
            using HttpResponseMessage response = await httpClient.PostAsync(url, new StringContent(content, Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
        }
        catch (Exception e)
        {
            PluginLogger?.Warning("Failed to send the response signature to {Url}, as {ErrorMessage}", url.AbsoluteUri, e.Message);
        }
    }

    private async Task SendResponseSignatureAsync(ulong requestId, byte[] txSign, KeyPair keyPair)
    {
        byte[] message = [.. keyPair.PublicKey.ToArray(), .. BitConverter.GetBytes(requestId), .. txSign];
        var sign = Crypto.Sign(message, keyPair.PrivateKey);
        var param = "\"" + Convert.ToBase64String(keyPair.PublicKey.ToArray()) + "\", " + requestId + ", \"" + Convert.ToBase64String(txSign) + "\",\"" + Convert.ToBase64String(sign) + "\"";
        var content = "{\"id\":" + Interlocked.Increment(ref counter) + ",\"jsonrpc\":\"2.0\",\"method\":\"submitoracleresponse\",\"params\":[" + param + "]}";

        var tasks = OracleSettings.Default.Nodes.Select(p => SendContentAsync(p, content));
        await Task.WhenAll(tasks);
    }

    internal async Task ProcessRequestAsync(DataCache snapshot, OracleRequest req, CancellationToken cancellation,
        OracleRetryState retryState = null)
    {
        PluginLogger?.Information("Process oracle request start: {OriginalTxid} <{Url}>", req.OriginalTxid, req.Url);

        retryState ??= GetRetryState(snapshot, NativeContract.Ledger.CurrentIndex(snapshot) + 1);
        var readyRequests = new List<(ulong Id, OracleRequest Request, Transaction BackupTx)>();
        foreach (var (requestId, request) in NativeContract.Oracle.GetRequestsByUrl(snapshot, req.Url))
        {
            if (!CanRetryRequest(requestId, retryState)) continue;

            var emptyResponse = new OracleResponse
            {
                Id = requestId,
                Code = OracleResponseCode.InsufficientFunds,
                Result = Array.Empty<byte>()
            };
            var emptyTx = CreateResponseTx(snapshot, request, emptyResponse, retryState.OracleNodes, _system.Settings);
            var backupTx = emptyTx is null ? null : CreateResponseTx(snapshot, request, new OracleResponse
            {
                Id = requestId,
                Code = OracleResponseCode.ConsensusUnreachable,
                Result = Array.Empty<byte>()
            }, retryState.OracleNodes, _system.Settings, true);

            if (emptyTx is null || backupTx is null)
            {
                DeferRequest(requestId, retryState);
                PluginLogger?.Warning("Cannot build an empty Oracle response for request {RequestId}; waiting for oracle roles or fees to change", requestId);
                continue;
            }
            readyRequests.Add((requestId, request, backupTx));
        }

        if (readyRequests.Count == 0) return;

        (OracleResponseCode code, string data) = await ProcessUrlAsync(req.Url, cancellation);

        PluginLogger?.Information("Process oracle request end: {OriginalTxid} <{Url}>, responseCode:{ResponseCode}, response:{Response}",
            req.OriginalTxid, req.Url, code, data);

        foreach (var (requestId, request, backupTx) in readyRequests)
        {
            var result = Array.Empty<byte>();
            var responseCode = code;
            if (responseCode == OracleResponseCode.Success)
            {
                try
                {
                    result = Filter(data, request.Filter);
                }
                catch (Exception ex)
                {
                    responseCode = OracleResponseCode.Error;
                    PluginLogger?.Warning("Filter '{Filter}' error: {ErrorMessage}", request.Filter, ex.Message);
                }
            }
            var response = new OracleResponse() { Id = requestId, Code = responseCode, Result = result };
            var responseTx = CreateResponseTx(snapshot, request, response, retryState.OracleNodes, _system.Settings);

            if (responseTx is null)
            {
                DeferRequest(requestId, retryState);
                PluginLogger?.Warning("Cannot build an Oracle response for request {RequestId}; waiting for oracle roles or fees to change", requestId);
                continue;
            }
            deferredRequests.TryRemove(requestId, out _);

            PluginLogger?.Information("Built response tx: {OriginalTxid}-({RequestId}) {ResponseTxHash}, responseCode:{ResponseCode}, result:{Result}, validUntilBlock:{ValidUntilBlock}, backupTx:{BackupTxHash}-{BackupValidUntilBlock}",
                req.OriginalTxid, requestId, responseTx.Hash, responseCode, result.ToHexString(), responseTx.ValidUntilBlock, backupTx.Hash, backupTx.ValidUntilBlock);

            var tasks = new List<Task>();
            foreach (var account in wallet.GetAccounts())
            {
                var oraclePub = account.GetKey()?.PublicKey;
                if (!account.HasKey || account.Lock || !retryState.OracleNodes.Contains(oraclePub)) continue;

                var txSign = responseTx.Sign(account.GetKey(), _system.Settings.Network);
                var backTxSign = backupTx.Sign(account.GetKey(), _system.Settings.Network);

                AddResponseTxSign(snapshot, requestId, oraclePub, txSign, responseTx, backupTx, backTxSign);
                tasks.Add(SendResponseSignatureAsync(requestId, txSign, account.GetKey()));

                PluginLogger?.Information("Send oracle sign data: {OriginalTxid}-[{ResponseTxHash}] Oracle node: {OracleNode}, Sign: {Sign}",
                    request.OriginalTxid, responseTx.Hash, oraclePub.ToString(), txSign.ToHexString());
            }
            await Task.WhenAll(tasks);
        }
    }

    private async Task ProcessRequestsAsync(CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                using (var snapshot = _system.GetSnapshotCache())
                {
                    var requests = NativeContract.Oracle.GetRequests(snapshot).ToArray();
                    SyncPendingQueue(requests.Select(p => p.Item1).ToHashSet());
                    OracleRetryState retryState = null;
                    var processedUrls = new HashSet<string>();
                    foreach (var (id, request) in requests)
                    {
                        if (cancellation.IsCancellationRequested) break;
                        if (finishedCache.ContainsKey(id) || (pendingQueue.TryGetValue(id, out OracleTask task) && task.Tx is not null))
                            continue;
                        retryState ??= GetRetryState(snapshot, NativeContract.Ledger.CurrentIndex(snapshot) + 1);
                        if (CanRetryRequest(id, retryState) && processedUrls.Add(request.Url))
                            await ProcessRequestAsync(snapshot, request, cancellation, retryState);
                    }
                }
                if (cancellation.IsCancellationRequested) break;
                await Task.Delay(500, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            lock (lifecycleLock)
            {
                DisposeProtocols();
                if (cancelSource.IsCancellationRequested)
                {
                    cancelSource.Dispose();
                    cancelSource = new CancellationTokenSource();
                }
                processingTask = null;
                status = OracleStatus.Stopped;
            }
        }
    }


    private void SyncPendingQueue(HashSet<ulong> onChainRequestIds)
    {
        foreach (var id in pendingQueue.Keys)
        {
            if (!onChainRequestIds.Contains(id)) pendingQueue.TryRemove(id, out _);
        }
        foreach (var id in deferredRequests.Keys)
        {
            if (!onChainRequestIds.Contains(id)) deferredRequests.TryRemove(id, out _);
        }
    }

    private OracleRetryState GetRetryState(DataCache snapshot, uint height)
        => new(
            NativeContract.RoleManagement.GetDesignatedByRole(snapshot, Role.Oracle, height),
            NativeContract.Policy.GetFeePerByte(snapshot),
            NativeContract.Policy.GetExecFeeFactorWithDecimals(_system.Settings, snapshot, height - 1));

    internal bool CanRetryRequest(ulong requestId, OracleRetryState state)
        => !deferredRequests.TryGetValue(requestId, out var deferredState) || !deferredState.Matches(state);

    internal void DeferRequest(ulong requestId, OracleRetryState state)
        => deferredRequests[requestId] = state;

    internal sealed class OracleRetryState(ECPoint[] oracleNodes, long feePerByte, System.Numerics.BigInteger execFeeFactor)
    {
        public ECPoint[] OracleNodes { get; } = oracleNodes;

        public bool Matches(OracleRetryState other)
            => FeePerByte == other.FeePerByte && ExecFeeFactor == other.ExecFeeFactor
                && OracleNodes.SequenceEqual(other.OracleNodes);

        private long FeePerByte { get; } = feePerByte;
        private System.Numerics.BigInteger ExecFeeFactor { get; } = execFeeFactor;
    }

    private async Task<(OracleResponseCode, string)> ProcessUrlAsync(string url, CancellationToken cancellation)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return (OracleResponseCode.Error, $"Invalid url:<{url}>");
        if (!protocols.TryGetValue(uri.Scheme, out IOracleProtocol protocol))
            return (OracleResponseCode.ProtocolNotSupported, $"Invalid Protocol:<{url}>");

        using CancellationTokenSource ctsTimeout = new(OracleSettings.Default.MaxOracleTimeout);
        using CancellationTokenSource ctsLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, ctsTimeout.Token);

        try
        {
            var result = await protocol.ProcessAsync(uri, ctsLinked.Token);
            cancellation.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (OracleResponseCode.Error, $"Request <{url}> Error:{ex.Message}");
        }
    }

    public static Transaction CreateResponseTx(DataCache snapshot, OracleRequest request, OracleResponse response,
        ECPoint[] oracleNodes, ProtocolSettings settings, bool useCurrentHeight = false)
    {
        var requestTx = NativeContract.Ledger.GetTransactionState(snapshot, request.OriginalTxid);
        var n = oracleNodes.Length;
        if (n == 0) return null;
        var m = n - (n - 1) / 3;
        var oracleSignContract = Contract.CreateMultiSigContract(m, oracleNodes);
        if (66 * m > Witness.MaxInvocationScript || oracleSignContract.Script.Length > Witness.MaxVerificationScript)
            return null;
        if (!SmartContract.Helper.IsMultiSigContract(oracleSignContract.Script, out var parameters))
            throw new InvalidOperationException("Invalid oracle multisignature contract.");

        uint height = NativeContract.Ledger.CurrentIndex(snapshot);
        var maxVUB = snapshot.GetMaxValidUntilBlockIncrement(settings);
        var validUntilBlock = requestTx.BlockIndex + maxVUB;
        while (useCurrentHeight && validUntilBlock <= height)
        {
            validUntilBlock += maxVUB;
        }
        var tx = new Transaction()
        {
            Version = 0,
            Nonce = unchecked((uint)response.Id),
            ValidUntilBlock = validUntilBlock,
            Signers = [
                new() { Account = NativeContract.Oracle.Hash, Scopes = WitnessScope.None },
                new() { Account = oracleSignContract.ScriptHash, Scopes = WitnessScope.None }
            ],
            Attributes = [response],
            Script = OracleResponse.FixedScript,
            Witnesses = new Witness[2]
        };

        var witnessDict = new Dictionary<UInt160, Witness>
        {
            [oracleSignContract.ScriptHash] = new Witness
            {
                InvocationScript = ReadOnlyMemory<byte>.Empty,
                VerificationScript = oracleSignContract.Script,
            },
            [NativeContract.Oracle.Hash] = Witness.Empty,
        };

        UInt160[] hashes = tx.GetScriptHashesForVerifying(snapshot);
        tx.Witnesses[0] = witnessDict[hashes[0]];
        tx.Witnesses[1] = witnessDict[hashes[1]];

        // Calculate network fee

        var oracleContract = NativeContract.ContractManagement.GetContract(snapshot, NativeContract.Oracle.Hash);
        using var engine = ApplicationEngine.Create(TriggerType.Verification, tx, snapshot.CloneCache(), settings: settings);
        ContractMethodDescriptor md = oracleContract.Manifest.Abi.GetMethod(ContractBasicMethod.Verify, ContractBasicMethod.VerifyPCount);
        engine.LoadContract(oracleContract, md, CallFlags.None);
        if (engine.Execute() != VMState.HALT) return null;
        tx.NetworkFee += engine.FeeConsumed;

        var executionFactor = NativeContract.Policy.GetExecFeeFactorWithDecimals(settings, snapshot, height);
        var networkFee = SmartContract.Helper.MultiSignatureContractCost(settings, height + 1, executionFactor, parameters);
        tx.NetworkFee += networkFee;

        // Base size for transaction: includes const_header + signers + script + hashes + witnesses, except attributes

        int sizeInv = 66 * m;
        int size = Transaction.HeaderSize + tx.Signers.GetVarSize() + tx.Script.GetVarSize()
            + hashes.Length.GetVarSize() + witnessDict[NativeContract.Oracle.Hash].Size
            + sizeInv.GetVarSize() + sizeInv + oracleSignContract.Script.GetVarSize();

        var feePerByte = NativeContract.Policy.GetFeePerByte(snapshot);
        if (response.Result.Length > OracleResponse.MaxResultSize)
        {
            response.Code = OracleResponseCode.ResponseTooLarge;
            response.Result = Array.Empty<byte>();
        }
        else if (tx.NetworkFee + (size + tx.Attributes.GetVarSize()) * feePerByte > request.GasForResponse)
        {
            response.Code = OracleResponseCode.InsufficientFunds;
            response.Result = Array.Empty<byte>();
        }
        size += tx.Attributes.GetVarSize();
        tx.NetworkFee += size * feePerByte;
        if (tx.NetworkFee > request.GasForResponse) return null;

        // Calcualte system fee

        tx.SystemFee = request.GasForResponse - tx.NetworkFee;

        return tx;
    }

    private void AddResponseTxSign(DataCache snapshot, ulong requestId, ECPoint oraclePub, byte[] sign,
        Transaction responseTx = null, Transaction backupTx = null, byte[] backupSign = null)
    {
        if (sign?.Length != SignatureLength)
            throw new RpcException(RpcErrorFactory.InvalidSignature($"Oracle response transaction signature must be {SignatureLength} bytes."));

        var task = pendingQueue.GetOrAdd(requestId, _ => new OracleTask
        {
            Id = requestId,
            Request = NativeContract.Oracle.GetRequest(snapshot, requestId),
            Signs = new ConcurrentDictionary<ECPoint, byte[]>(),
            BackupSigns = new ConcurrentDictionary<ECPoint, byte[]>()
        });

        if (responseTx != null)
        {
            task.Tx = responseTx;
            RemoveInvalidCachedSignatures(task.Tx, task.Signs, _system.Settings.Network);
        }
        if (backupTx != null)
        {
            task.BackupTx = backupTx;
            RemoveInvalidCachedSignatures(task.BackupTx, task.BackupSigns, _system.Settings.Network);
            task.BackupSigns.TryAdd(oraclePub, backupSign);
        }
        if (task.Tx == null)
        {
            task.Signs.TryAdd(oraclePub, sign);
            task.BackupSigns.TryAdd(oraclePub, sign);
            return;
        }

        if (Crypto.VerifySignature(task.Tx.GetSignData(_system.Settings.Network), sign, oraclePub))
            task.Signs.TryAdd(oraclePub, sign);
        else if (Crypto.VerifySignature(task.BackupTx.GetSignData(_system.Settings.Network), sign, oraclePub))
            task.BackupSigns.TryAdd(oraclePub, sign);
        else
            throw new RpcException(RpcErrorFactory.InvalidSignature($"Invalid oracle response transaction signature from '{oraclePub}'."));

        if (CheckTxSign(snapshot, task.Tx, task.Signs) || CheckTxSign(snapshot, task.BackupTx, task.BackupSigns))
        {
            MarkRequestFinished(requestId);
            pendingQueue.TryRemove(requestId, out _);
        }
    }

    internal static void RemoveInvalidCachedSignatures(Transaction tx, ConcurrentDictionary<ECPoint, byte[]> signs, uint network)
    {
        var data = tx.GetSignData(network);
        signs.Where(p => p.Value.Length != SignatureLength || !Crypto.VerifySignature(data, p.Value, p.Key))
            .ForEach(p => signs.Remove(p.Key, out _));
    }

    internal void MarkRequestFinished(ulong requestId)
    {
        finishedCache.TryAdd(requestId, TimeProvider.Current.UtcNow);
    }

    public static byte[] Filter(string input, string filterArgs)
    {
        if (string.IsNullOrEmpty(filterArgs))
            return input.ToStrictUtf8Bytes();

        JToken beforeObject = JToken.Parse(input);
        JArray afterObjects = beforeObject.JsonPath(filterArgs);
        return afterObjects.ToByteArray(false);
    }

    private bool CheckTxSign(DataCache snapshot, Transaction tx, ConcurrentDictionary<ECPoint, byte[]> OracleSigns)
    {
        uint height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
        if (tx.ValidUntilBlock <= height)
        {
            return false;
        }
        ECPoint[] oraclesNodes = NativeContract.RoleManagement.GetDesignatedByRole(snapshot, Role.Oracle, height);
        int neededThreshold = oraclesNodes.Length - (oraclesNodes.Length - 1) / 3;
        if (OracleSigns.Count >= neededThreshold)
        {
            var contract = Contract.CreateMultiSigContract(neededThreshold, oraclesNodes);
            var sb = new ScriptBuilder();
            foreach (var (_, sign) in OracleSigns.OrderBy(p => p.Key))
            {
                sb.EmitPush(sign);
                if (--neededThreshold == 0) break;
            }
            var idx = tx.GetScriptHashesForVerifying(snapshot)[0] == contract.ScriptHash ? 0 : 1;
            tx.Witnesses[idx].InvocationScript = sb.ToArray();

            PluginLogger?.Information("Send response tx: responseTx={ResponseTxHash}", tx.Hash);

            _system.Blockchain.Tell(tx);
            return true;
        }
        return false;
    }

    private static bool CheckOracleAvailable(DataCache snapshot, out ECPoint[] oracles)
    {
        uint height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
        oracles = NativeContract.RoleManagement.GetDesignatedByRole(snapshot, Role.Oracle, height);
        return oracles.Length > 0;
    }

    private static bool CheckOracleAccount(ISigner signer, ECPoint[] oracles)
    {
        return signer is not null && oracles.Any(p => signer.ContainsSignable(p));
    }

    internal static List<(KeyPair Key, byte[] Sign)> CollectRefreshSignatures(Wallet wallet, IReadOnlyDictionary<ECPoint, byte[]> backupSigns)
    {
        var matches = new List<(KeyPair Key, byte[] Sign)>();
        foreach (var account in wallet.GetAccounts())
        {
            if (!account.HasKey || account.Lock) continue;
            var key = account.GetKey();
            if (key is null) continue;
            if (backupSigns.TryGetValue(key.PublicKey, out byte[] sign))
                matches.Add((key, sign));
        }
        return matches;
    }

    class OracleTask
    {
        public ulong Id;
        public OracleRequest Request;
        public Transaction Tx;
        public Transaction BackupTx;
        public ConcurrentDictionary<ECPoint, byte[]> Signs;
        public ConcurrentDictionary<ECPoint, byte[]> BackupSigns;
        public readonly DateTime Timestamp = TimeProvider.Current.UtcNow;
    }

    internal enum OracleStatus
    {
        Unstarted,
        Running,
        Stopping,
        Stopped,
    }
}
