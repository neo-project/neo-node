// Copyright (C) 2015-2026 The Neo Project.
//
// UT_OracleService.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.Network.P2P.Payloads;
using Neo.Plugins.OracleService.Protocols;
using Neo.Plugins.RpcServer;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using static Neo.Plugins.OracleService.Tests.TestBlockchain;

namespace Neo.Plugins.OracleService.Tests;

[TestClass]
public class UT_OracleService
{
    [TestMethod]
    public void SubmitOracleResponseRejectsInvalidTransactionSignatureLength()
    {
        var oracle = new OracleService { status = OracleService.OracleStatus.Running };
        try
        {
            foreach (var length in new[] { 0, OracleService.SignatureLength - 1, OracleService.SignatureLength + 1 })
            {
                var error = Assert.ThrowsExactly<RpcException>(() =>
                    oracle.SubmitOracleResponse([], 1, new byte[length], []));
                Assert.AreEqual(RpcError.InvalidSignature.Code, error.HResult);
            }
            Assert.AreEqual(OracleService.OracleStatus.Running, oracle.status);
        }
        finally
        {
            oracle.status = OracleService.OracleStatus.Stopped;
            oracle.Dispose();
        }
    }

    [TestMethod]
    public void SubmitOracleResponseRejectsInvalidMessageSignatureLength()
    {
        var oracle = new OracleService { status = OracleService.OracleStatus.Running };
        try
        {
            foreach (var length in new[] { 0, OracleService.SignatureLength - 1, OracleService.SignatureLength + 1 })
            {
                var error = Assert.ThrowsExactly<RpcException>(() =>
                    oracle.SubmitOracleResponse([], 1, new byte[OracleService.SignatureLength], new byte[length]));
                Assert.AreEqual(RpcError.InvalidSignature.Code, error.HResult);
            }
        }
        finally
        {
            oracle.status = OracleService.OracleStatus.Stopped;
            oracle.Dispose();
        }
    }

    [TestMethod]
    public void RemoveInvalidCachedSignaturesPreservesValidSignatures()
    {
        var network = TestUtils.settings.Network;
        var validKey = s_walletAccount.GetKey();
        var malformedKey = TestUtils.GenerateTestWallet("pwd").CreateAccount()!.GetKey()!;
        var responseTx = new Transaction { Nonce = 1, Script = new byte[] { 1 }, Signers = [], Attributes = [], Witnesses = [] };
        var backupTx = new Transaction { Nonce = 2, Script = new byte[] { 1 }, Signers = [], Attributes = [], Witnesses = [] };
        var responseSignature = responseTx.Sign(validKey, network);
        var backupSignature = backupTx.Sign(validKey, network);
        var signs = new ConcurrentDictionary<ECPoint, byte[]>(
            new Dictionary<ECPoint, byte[]> { [validKey.PublicKey] = responseSignature, [malformedKey.PublicKey] = new byte[OracleService.SignatureLength - 1] });
        var backupSigns = new ConcurrentDictionary<ECPoint, byte[]>(
            new Dictionary<ECPoint, byte[]> { [validKey.PublicKey] = backupSignature, [malformedKey.PublicKey] = new byte[OracleService.SignatureLength + 1] });

        OracleService.RemoveInvalidCachedSignatures(responseTx, signs, network);
        OracleService.RemoveInvalidCachedSignatures(backupTx, backupSigns, network);

        Assert.HasCount(1, signs);
        Assert.HasCount(1, backupSigns);
        CollectionAssert.AreEqual(responseSignature, signs[validKey.PublicKey]);
        CollectionAssert.AreEqual(backupSignature, backupSigns[validKey.PublicKey]);
        Assert.IsFalse(signs.ContainsKey(malformedKey.PublicKey));
        Assert.IsFalse(backupSigns.ContainsKey(malformedKey.PublicKey));
    }

    [TestMethod]
    public void TestFilter()
    {
        var json = """
        {
            "Stores": ["Lambton Quay",  "Willis Street"],
            "Manufacturers": [{
                "Name": "Acme Co",
                "Products": [{ "Name": "Anvil", "Price": 50 }]
            },{
                "Name": "Contoso",
                "Products": [
                    { "Name": "Elbow Grease", "Price": 99.95 },
                    { "Name": "Headlight Fluid", "Price": 4 }
                ]
            }]
        }
        """;
        Assert.AreEqual(@"[""Acme Co""]", OracleService.Filter(json, "$.Manufacturers[0].Name").ToStrictUtf8String());
        Assert.AreEqual("[50]", OracleService.Filter(json, "$.Manufacturers[0].Products[0].Price").ToStrictUtf8String());
        Assert.AreEqual(@"[""Elbow Grease""]",
            OracleService.Filter(json, "$.Manufacturers[1].Products[0].Name").ToStrictUtf8String());
        Assert.AreEqual(@"[{""Name"":""Elbow Grease"",""Price"":99.95}]",
            OracleService.Filter(json, "$.Manufacturers[1].Products[0]").ToStrictUtf8String());
    }

    [TestMethod]
    [DataRow("$", "[null]")]
    [DataRow("$[-1:]", "[]")]
    [DataRow("$.a", "[]")]
    [DataRow("$.a.b", "[]")]
    [DataRow("$..a", "[]")]
    [DataRow("$['a']", "[]")]
    [DataRow("$[0]", "[]")]
    [DataRow("$[0].a", "[]")]
    [DataRow("$[0,1]", "[]")]
    [DataRow("$[*]", "[]")]
    [DataRow("$.*", "[]")]
    [DataRow("$.a.a.a.a.a.a", "[]")]
    public void TestFilter_NullRoot(string filter, string expected)
    {
        Assert.AreEqual(expected, OracleService.Filter("null", filter).ToStrictUtf8String());
        Assert.AreEqual(expected, OracleService.Filter(" \t\r\nnull\n", filter).ToStrictUtf8String());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(null)]
    public void TestFilter_NullRootWithoutFilter(string filter)
    {
        // Without a filter, the body is passed through unchanged.
        Assert.AreEqual(" null\n", OracleService.Filter(" null\n", filter).ToStrictUtf8String());
    }

    [TestMethod]
    [DataRow("$[")]
    [DataRow("$.")]
    [DataRow("$$")]
    [DataRow("invalid")]
    public void TestFilter_NullRootWithInvalidFilter(string filter)
    {
        Assert.ThrowsExactly<FormatException>(() => OracleService.Filter("null", filter));
    }

    [TestMethod]
    public void TestFilter_NullRootKeepsMaxDepth()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => OracleService.Filter("null", "$.a.a.a.a.a.a.a"));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("nul")]
    [DataRow("null null")]
    public void TestFilter_MalformedJson(string input)
    {
        Assert.ThrowsExactly<FormatException>(() => OracleService.Filter(input, "$"));
    }

    [TestMethod]
    [DataRow("5", "$", "[5]")]
    [DataRow("false", "$", "[false]")]
    [DataRow("true", "$[-1:]", "[]")]
    [DataRow("\"null\"", "$", "[\"null\"]")]
    [DataRow("[null]", "$[0]", "[null]")]
    [DataRow("{\"a\":null}", "$.a", "[null]")]
    public void TestFilter_NonNullRoot(string input, string filter, string expected)
    {
        Assert.AreEqual(expected, OracleService.Filter(input, filter).ToStrictUtf8String());
    }

    [TestMethod]
    public void CollectRefreshSignatures_WatchOnlyDoesNotThrow()
    {
        var wallet = TestUtils.GenerateTestWallet("pwd");
        wallet.CreateAccount(UInt160.Zero);
        var signs = new Dictionary<ECPoint, byte[]>();

        var matches = OracleService.CollectRefreshSignatures(wallet, signs);
        Assert.IsEmpty(matches);
    }

    [TestMethod]
    public void CollectRefreshSignatures_WatchOnlyThenKeyedStillMatches()
    {
        var wallet = TestUtils.GenerateTestWallet("pwd");
        wallet.CreateAccount(UInt160.Parse("0x0000000000000000000000000000000000000001"));
        var keyed = wallet.CreateAccount();
        Assert.IsNotNull(keyed);
        var key = keyed.GetKey();
        Assert.IsNotNull(key);

        byte[] signature = [1, 2, 3];
        var signs = new Dictionary<ECPoint, byte[]> { [key.PublicKey] = signature };

        var matches = OracleService.CollectRefreshSignatures(wallet, signs);
        Assert.HasCount(1, matches);
        Assert.AreEqual(key.PublicKey, matches[0].Key.PublicKey);
        CollectionAssert.AreEqual(signature, matches[0].Sign);
    }

    [TestMethod]
    public void CollectRefreshSignatures_SkipsLockedAccount()
    {
        var wallet = TestUtils.GenerateTestWallet("pwd");
        var account = wallet.CreateAccount();
        Assert.IsNotNull(account);
        var key = account.GetKey();
        Assert.IsNotNull(key);
        account.Lock = true;

        var signs = new Dictionary<ECPoint, byte[]> { [key.PublicKey] = new byte[] { 9 } };
        var matches = OracleService.CollectRefreshSignatures(wallet, signs);
        Assert.IsEmpty(matches);
    }

    [TestMethod]
    public void CollectRefreshSignatures_IgnoresUnrelatedKeys()
    {
        var wallet = TestUtils.GenerateTestWallet("pwd");
        wallet.CreateAccount();
        var other = TestUtils.GenerateTestWallet("pwd").CreateAccount()!.GetKey()!;
        var signs = new Dictionary<ECPoint, byte[]> { [other.PublicKey] = new byte[] { 4 } };

        var matches = OracleService.CollectRefreshSignatures(wallet, signs);
        Assert.IsEmpty(matches);
    }

    [TestMethod]
    public async Task ProcessRequestAsync_FilterExceedingMaxResultSize_ReturnsResponseTooLarge()
    {
        using var snapshot = GetTestSnapshotCache();
        using var oracle = new OracleService { _system = s_theNeoSystem };
        oracle.protocols["https"] = new TrackingProtocol { ResponseBody = new string('a', OracleResponse.MaxResultSize) };

        var nodes = new[]
        {
            s_walletAccount.GetKey().PublicKey,
            new KeyPair(Enumerable.Repeat((byte)2, 32).ToArray()).PublicKey
        }.OrderBy(p => p).ToArray();
        uint height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
        var roleKey = new KeyBuilder(NativeContract.RoleManagement.Id, (byte)Role.Oracle).AddBigEndian(height);
        var roleNodes = new Neo.VM.Types.Array(nodes.Select(p => (Neo.VM.Types.StackItem)p.ToArray()));
        snapshot.Add(roleKey, new StorageItem(BinarySerializer.Serialize(roleNodes, ExecutionEngineLimits.Default)));

        // Wrapping the max-size JSON string with quotes in "$" exceeds MaxResultSize.
        const string url = "https://example.invalid/oversized-filtered";
        oracle.protocols["https"] = new TrackingProtocol { ResponseBody = $"\"{new string('a', OracleResponse.MaxResultSize - 2)}\"" };
        snapshot.Add(NativeContract.Ledger.CreateStorageKey(11, UInt256.Zero), new(new TransactionState
        {
            BlockIndex = 1,
            Transaction = new() { Signers = [], Attributes = [], ValidUntilBlock = 1, Witnesses = [] }
        }));

        var request = new OracleRequest
        {
            OriginalTxid = UInt256.Zero,
            GasForResponse = 100_000_000,
            Url = url,
            Filter = "$",
            CallbackContract = UInt160.Zero,
            CallbackMethod = "callback",
            UserData = []
        };
        snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 7).AddBigEndian(1UL), new StorageItem(request));
        snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 6).Add(Crypto.Hash160(url.ToStrictUtf8Bytes())),
            new StorageItem(BinarySerializer.Serialize(new Neo.VM.Types.Array { 1 }, ExecutionEngineLimits.Default)));

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(OracleService).GetField("wallet", flags)!.SetValue(oracle, s_wallet);
        var processRequest = typeof(OracleService).GetMethod("ProcessRequestAsync", flags)!;
        await (Task)processRequest.Invoke(oracle, [snapshot, request, CancellationToken.None])!;

        var pendingQueue = (IDictionary)typeof(OracleService).GetField("pendingQueue", flags)!.GetValue(oracle)!;
        Assert.IsTrue(pendingQueue.Contains(1UL));
        var taskObj = pendingQueue[1UL]!;
        var tx = (Transaction)taskObj.GetType().GetField("Tx")!.GetValue(taskObj)!;
        var attr = tx.GetAttribute<OracleResponse>();
        Assert.IsNotNull(attr);
        Assert.AreEqual(OracleResponseCode.ResponseTooLarge, attr.Code);
        Assert.AreEqual(0, attr.Result.Length);
    }

    [TestMethod]
    public async Task ProcessRequestAsync_DnsProtocolUsesRawBytesAndEnforcesMaxResultSize()
    {
        using var snapshot = GetTestSnapshotCache();
        using var oracle = new OracleService { _system = s_theNeoSystem };
        byte[] rawPayload = [0x30, 0x01, 0x02];
        oracle.protocols["dns"] = new RawBytesProtocol { ResponseBytes = rawPayload };

        var nodes = new[]
        {
            s_walletAccount.GetKey().PublicKey,
            new KeyPair(Enumerable.Repeat((byte)2, 32).ToArray()).PublicKey
        }.OrderBy(p => p).ToArray();
        uint height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
        var roleKey = new KeyBuilder(NativeContract.RoleManagement.Id, (byte)Role.Oracle).AddBigEndian(height);
        var roleNodes = new Neo.VM.Types.Array(nodes.Select(p => (Neo.VM.Types.StackItem)p.ToArray()));
        snapshot.Add(roleKey, new StorageItem(BinarySerializer.Serialize(roleNodes, ExecutionEngineLimits.Default)));

        const string url = "dns://cloudflare-dns.com/example.com?TYPE=A";
        snapshot.Add(NativeContract.Ledger.CreateStorageKey(11, UInt256.Zero), new(new TransactionState
        {
            BlockIndex = 1,
            Transaction = new() { Signers = [], Attributes = [], ValidUntilBlock = 1, Witnesses = [] }
        }));

        var request = new OracleRequest
        {
            OriginalTxid = UInt256.Zero,
            GasForResponse = 100_000_000,
            Url = url,
            Filter = "",
            CallbackContract = UInt160.Zero,
            CallbackMethod = "callback",
            UserData = []
        };
        snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 7).AddBigEndian(1UL), new StorageItem(request));
        snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 6).Add(Crypto.Hash160(url.ToStrictUtf8Bytes())),
            new StorageItem(BinarySerializer.Serialize(new Neo.VM.Types.Array { 1 }, ExecutionEngineLimits.Default)));

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(OracleService).GetField("wallet", flags)!.SetValue(oracle, s_wallet);
        var processRequest = typeof(OracleService).GetMethod("ProcessRequestAsync", flags)!;
        await (Task)processRequest.Invoke(oracle, [snapshot, request, CancellationToken.None])!;

        var pendingQueue = (IDictionary)typeof(OracleService).GetField("pendingQueue", flags)!.GetValue(oracle)!;
        Assert.IsTrue(pendingQueue.Contains(1UL));
        var taskObj = pendingQueue[1UL]!;
        var tx = (Transaction)taskObj.GetType().GetField("Tx")!.GetValue(taskObj)!;
        var attr = tx.GetAttribute<OracleResponse>();
        Assert.IsNotNull(attr);
        Assert.AreEqual(OracleResponseCode.Success, attr.Code);
        CollectionAssert.AreEqual(rawPayload, attr.Result.ToArray());
    }

    [TestMethod]
    public void TestCreateOracleResponseTx()
    {
        var snapshotCache = TestBlockchain.GetTestSnapshotCache();
        var index = NativeContract.Ledger.CurrentIndex(snapshotCache);
        var executionFactor = NativeContract.Policy.GetExecFeeFactorWithDecimals(TestUtils.settings, snapshotCache, index);
        Assert.AreEqual(30L, (long)(executionFactor / ApplicationEngine.FeeFactor));

        var feePerByte = NativeContract.Policy.GetFeePerByte(snapshotCache);
        Assert.AreEqual(1000, feePerByte);

        OracleRequest request = new()
        {
            OriginalTxid = UInt256.Zero,
            GasForResponse = 100000000 * 1,
            Url = "https://127.0.0.1/test",
            Filter = "",
            CallbackContract = UInt160.Zero,
            CallbackMethod = "callback",
            UserData = []
        };

        byte Prefix_Transaction = 11;
        snapshotCache.Add(NativeContract.Ledger.CreateStorageKey(Prefix_Transaction, request.OriginalTxid), new(new TransactionState()
        {
            BlockIndex = 1,
            Transaction = new()
            {
                Signers = [],
                Attributes = [],
                ValidUntilBlock = 1,
                Witnesses = []
            }
        }));

        OracleResponse response = new() { Id = 1, Code = OracleResponseCode.Success, Result = new byte[] { 0x00 } };
        ECPoint[] oracleNodes = [ECCurve.Secp256r1.G];
        var tx = OracleService.CreateResponseTx(snapshotCache, request, response, oracleNodes, TestUtils.settings);

        Assert.AreEqual(166, tx.Size);
        Assert.AreEqual(2198650, tx.NetworkFee);
        Assert.AreEqual(97801350, tx.SystemFee);

        // case (2) The size of attribute exceed the maximum limit

        request.GasForResponse = 0_10000000;
        response.Result = new byte[10250];
        tx = OracleService.CreateResponseTx(snapshotCache, request, response, oracleNodes, TestUtils.settings);
        Assert.AreEqual(165, tx.Size);
        Assert.AreEqual(OracleResponseCode.InsufficientFunds, response.Code);
        Assert.AreEqual(2197650, tx.NetworkFee);
        Assert.AreEqual(7802350, tx.SystemFee);
    }

    [TestMethod]
    public void TestCreateOracleResponseTxUsesNextBlockFeeRules()
    {
        var snapshotCache = TestBlockchain.GetTestSnapshotCache();
        var index = NativeContract.Ledger.CurrentIndex(snapshotCache);
        OracleRequest request = new()
        {
            OriginalTxid = UInt256.Zero,
            GasForResponse = 100000000,
            Url = "https://127.0.0.1/test",
            Filter = "",
            CallbackContract = UInt160.Zero,
            CallbackMethod = "callback",
            UserData = []
        };

        const byte TransactionPrefix = 11;
        snapshotCache.Add(NativeContract.Ledger.CreateStorageKey(TransactionPrefix, request.OriginalTxid), new(new TransactionState()
        {
            BlockIndex = 1,
            Transaction = new() { Signers = [], Attributes = [], ValidUntilBlock = 1, Witnesses = [] }
        }));

        ECPoint[] oracleNodes = [ECCurve.Secp256r1.G];
        var nextBlockSettings = TestUtils.settings with { Hardforks = TestUtils.settings.Hardforks.SetItem(Hardfork.HF_Huyao, index + 1) };
        var laterSettings = TestUtils.settings with { Hardforks = TestUtils.settings.Hardforks.SetItem(Hardfork.HF_Huyao, index + 2) };
        var nextBlockTx = OracleService.CreateResponseTx(snapshotCache, request,
            new() { Id = 1, Code = OracleResponseCode.Success, Result = new byte[] { 0x00 } }, oracleNodes, nextBlockSettings);
        var laterTx = OracleService.CreateResponseTx(snapshotCache, request,
             new() { Id = 1, Code = OracleResponseCode.Success, Result = new byte[] { 0x00 } }, oracleNodes, laterSettings);
        Assert.IsNotNull(nextBlockTx);
        Assert.IsNotNull(laterTx);
        Assert.AreEqual(1319081, nextBlockTx.NetworkFee);
        Assert.AreEqual(2198650, laterTx.NetworkFee);
    }

    [TestMethod]
    public void TestMarkRequestFinishedUsesCurrentTimestamp()
    {
        var oracle = new OracleService();

        var before = TimeProvider.Current.UtcNow;
        oracle.MarkRequestFinished(1ul);
        var after = TimeProvider.Current.UtcNow;

        var finishedCache = oracle.finishedCache;
        Assert.IsTrue(finishedCache.TryGetValue(1ul, out var timestamp));
        Assert.IsTrue(timestamp >= before && timestamp <= after);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(8)]
    [DataRow(9)]
    [DataRow(22)]
    [DataRow(23)]
    [DataRow(32)]
    public void ResponseBudgetNeverProducesNegativeSystemFee(int count)
    {
        using var snapshot = TestBlockchain.GetTestSnapshotCache();
        var request = new OracleRequest
        {
            OriginalTxid = UInt256.Zero,
            GasForResponse = 10_000_000,
            Url = "https://example.invalid/test",
            Filter = "",
            CallbackContract = UInt160.Zero,
            CallbackMethod = "callback",
            UserData = []
        };
        snapshot.Add(NativeContract.Ledger.CreateStorageKey(11, request.OriginalTxid), new(new TransactionState
        {
            BlockIndex = 1,
            Transaction = new() { Signers = [], Attributes = [], ValidUntilBlock = 1, Witnesses = [] }
        }));
        var nodes = Enumerable.Range(1, count)
            .Select(i => new KeyPair(Enumerable.Repeat((byte)i, 32).ToArray()).PublicKey).ToArray();
        foreach (bool backup in new[] { false, true })
        {
            var response = new OracleResponse
            {
                Id = 1,
                Code = backup ? OracleResponseCode.ConsensusUnreachable : OracleResponseCode.Success,
                Result = backup ? ReadOnlyMemory<byte>.Empty : new byte[] { 0 }
            };
            var tx = OracleService.CreateResponseTx(snapshot, request, response, nodes, TestUtils.settings, backup);
            if (count == 0 || count >= 9)
                Assert.IsNull(tx);
            else
            {
                Assert.IsNotNull(tx);
                Assert.IsTrue(tx.SystemFee >= 0);
                _ = tx.ToArray().AsSerializable<Transaction>();
            }
        }

        // Exact minimum budget and one datoshi below it, including the empty-result fallback.
        request.GasForResponse = 100_000_000;
        var empty = new OracleResponse { Id = 1, Code = OracleResponseCode.InsufficientFunds, Result = ReadOnlyMemory<byte>.Empty };
        if (count == 0 || count >= 23)
        {
            Assert.IsNull(OracleService.CreateResponseTx(snapshot, request, empty, nodes, TestUtils.settings));
            return;
        }
        var minimum = OracleService.CreateResponseTx(snapshot, request, empty, nodes, TestUtils.settings).NetworkFee;
        request.GasForResponse = minimum;
        var exact = OracleService.CreateResponseTx(snapshot, request, empty, nodes, TestUtils.settings);
        Assert.IsNotNull(exact);
        Assert.AreEqual(0L, exact.SystemFee);
        _ = exact.ToArray().AsSerializable<Transaction>();
        request.GasForResponse--;
        Assert.IsNull(OracleService.CreateResponseTx(snapshot, request, empty, nodes, TestUtils.settings));

        // A subsequent role change can make the original request affordable again.
        request.GasForResponse = 10_000_000;
        var recovered = OracleService.CreateResponseTx(snapshot, request, empty, [nodes[0]], TestUtils.settings, true);
        Assert.IsNotNull(recovered);
        _ = recovered.ToArray().AsSerializable<Transaction>();
    }


    [TestMethod]
    public async Task ProcessRequestAsyncSkipsUnaffordableResponseAndContinues()
    {
        using var snapshot = GetTestSnapshotCache();
        using var oracle = new OracleService { _system = s_theNeoSystem };
        oracle.protocols["https"] = new TrackingProtocol();

        // Nine designated nodes make the minimum response budget insufficient.
        var nodes = Enumerable.Range(1, 8)
            .Select(i => new KeyPair(Enumerable.Repeat((byte)i, 32).ToArray()).PublicKey)
            .Append(s_walletAccount.GetKey().PublicKey).OrderBy(p => p).ToArray();
        uint height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
        var roleKey = new KeyBuilder(NativeContract.RoleManagement.Id, (byte)Role.Oracle).AddBigEndian(height);
        var roleNodes = new Neo.VM.Types.Array(nodes.Select(p => (Neo.VM.Types.StackItem)p.ToArray()));
        snapshot.Add(roleKey, new StorageItem(BinarySerializer.Serialize(roleNodes, ExecutionEngineLimits.Default)));

        const string url = "https://example.invalid/test";
        snapshot.Add(NativeContract.Ledger.CreateStorageKey(11, UInt256.Zero), new(new TransactionState
        {
            BlockIndex = 1,
            Transaction = new() { Signers = [], Attributes = [], ValidUntilBlock = 1, Witnesses = [] }
        }));

        OracleRequest AddRequest(ulong id, long budget)
        {
            var request = new OracleRequest
            {
                OriginalTxid = UInt256.Zero,
                GasForResponse = budget,
                Url = url,
                Filter = "",
                CallbackContract = UInt160.Zero,
                CallbackMethod = "callback",
                UserData = []
            };
            snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 7).AddBigEndian(id), new StorageItem(request));
            return request;
        }

        var unaffordable = AddRequest(1, 10_000_000);
        AddRequest(2, 100_000_000);
        var ids = new Neo.VM.Types.Array { 1, 2 };
        snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 6).Add(Crypto.Hash160(url.ToStrictUtf8Bytes())),
            new StorageItem(BinarySerializer.Serialize(ids, ExecutionEngineLimits.Default)));

        // Only one oracle key is available, so valid responses remain in the pending queue.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(OracleService).GetField("wallet", flags)!.SetValue(oracle, s_wallet);
        var processRequest = typeof(OracleService).GetMethod("ProcessRequestAsync", flags)!;
        await (Task)processRequest.Invoke(oracle, [snapshot, unaffordable, CancellationToken.None])!;

        var pendingQueue = (IDictionary)typeof(OracleService).GetField("pendingQueue", flags)!.GetValue(oracle)!;
        Assert.IsFalse(pendingQueue.Contains(1UL));
        Assert.IsFalse(oracle.finishedCache.ContainsKey(1UL));
        Assert.IsTrue(pendingQueue.Contains(2UL));
    }

    [TestMethod]
    public async Task TestStartAfterStopUsesFreshCancellationSource()
    {
        ResetStore();
        InitializeContract();
        DesignateOracleRole();

        var oracle = new OracleService
        {
            _system = s_theNeoSystem
        };
        Task firstRun = Task.CompletedTask;
        Task secondRun = Task.CompletedTask;

        try
        {
            firstRun = oracle.Start(s_wallet);
            await Task.Delay(100);
            StopOracle(oracle);
            await firstRun.WaitAsync(TimeSpan.FromSeconds(5));

            secondRun = oracle.Start(s_wallet);
            await Task.Delay(100);

            Assert.IsFalse(oracle.cancelSource.IsCancellationRequested);
        }
        finally
        {
            StopOracle(oracle);
            await secondRun.WaitAsync(TimeSpan.FromSeconds(5));
            oracle.Dispose();
        }
    }

    [TestMethod]
    public async Task TimerFromStoppedRunDoesNotCleanUpAfterRestart()
    {
        ResetStore();
        InitializeContract();
        DesignateOracleRole();

        using var oracle = new OracleService { _system = s_theNeoSystem };
        var firstRun = oracle.Start(s_wallet);
        var firstToken = oracle.cancelSource.Token;
        oracle.OnStop();
        await firstRun.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(firstToken.IsCancellationRequested);

        var secondRun = oracle.Start(s_wallet);
        try
        {
            Assert.AreEqual(OracleService.OracleStatus.Running, oracle.status);
            oracle.finishedCache[1] = TimeProvider.Current.UtcNow.AddDays(-4);
            await oracle.OnTimerAsync(firstToken);
            Assert.IsTrue(oracle.finishedCache.ContainsKey(1));

            await oracle.OnTimerAsync(oracle.cancelSource.Token);
            Assert.IsFalse(oracle.finishedCache.ContainsKey(1));
        }
        finally
        {
            oracle.OnStop();
            await secondRun.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    public void TestStartWhileStoppingDoesNotResetCurrentRun()
    {
        var oracle = new OracleService();

        var currentRun = Task.CompletedTask;
        oracle.status = OracleService.OracleStatus.Stopping;
        oracle.processingTask = currentRun;
        var cancellationSource = oracle.cancelSource;

        Task returnedRun = oracle.Start(null!);

        Assert.AreSame(currentRun, returnedRun);
        Assert.AreSame(cancellationSource, oracle.cancelSource);
        oracle.status = OracleService.OracleStatus.Stopped;
        oracle.Dispose();
    }

    [TestMethod]
    public async Task TestStartDisposesStaleProtocols()
    {
        ResetStore();
        InitializeContract();
        DesignateOracleRole();

        var oracle = new OracleService();
        var protocol = new TrackingProtocol();
        oracle._system = s_theNeoSystem;
        oracle.protocols["stale"] = protocol;

        Task run = Task.CompletedTask;
        try
        {
            run = oracle.Start(s_wallet);
            await Task.Delay(100);

            Assert.IsTrue(protocol.Disposed);
        }
        finally
        {
            StopOracle(oracle);
            await run.WaitAsync(TimeSpan.FromSeconds(5));
            oracle.Dispose();
        }
    }

    [TestMethod]
    [DataRow("$", OracleResponseCode.Success, "[null]")]
    [DataRow("$[-1:]", OracleResponseCode.Success, "[]")]
    [DataRow("$[", OracleResponseCode.Error, "")]
    public async Task ProcessRequestAsync_NullRootWithFilter_BuildsResponse(string filter,
        OracleResponseCode expectedCode, string expectedResult)
    {
        using var snapshot = GetTestSnapshotCache();
        using var oracle = new OracleService { _system = s_theNeoSystem };
        oracle.protocols["https"] = new TrackingProtocol { ResponseBody = "null" };

        var nodes = new[]
        {
            s_walletAccount.GetKey().PublicKey,
            new KeyPair(Enumerable.Repeat((byte)2, 32).ToArray()).PublicKey
        }.OrderBy(p => p).ToArray();
        uint height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
        var roleKey = new KeyBuilder(NativeContract.RoleManagement.Id, (byte)Role.Oracle).AddBigEndian(height);
        var roleNodes = new Neo.VM.Types.Array(nodes.Select(p => (Neo.VM.Types.StackItem)p.ToArray()));
        snapshot.Add(roleKey, new StorageItem(BinarySerializer.Serialize(roleNodes, ExecutionEngineLimits.Default)));

        const string url = "https://example.invalid/null-json";
        snapshot.Add(NativeContract.Ledger.CreateStorageKey(11, UInt256.Zero), new(new TransactionState
        {
            BlockIndex = 1,
            Transaction = new() { Signers = [], Attributes = [], ValidUntilBlock = 1, Witnesses = [] }
        }));

        var request = new OracleRequest
        {
            OriginalTxid = UInt256.Zero,
            GasForResponse = 100_000_000,
            Url = url,
            Filter = filter,
            CallbackContract = UInt160.Zero,
            CallbackMethod = "callback",
            UserData = []
        };
        snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 7).AddBigEndian(1UL), new StorageItem(request));
        snapshot.Add(new KeyBuilder(NativeContract.Oracle.Id, 6).Add(Crypto.Hash160(url.ToStrictUtf8Bytes())),
            new StorageItem(BinarySerializer.Serialize(new Neo.VM.Types.Array { 1 }, ExecutionEngineLimits.Default)));

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(OracleService).GetField("wallet", flags)!.SetValue(oracle, s_wallet);
        var processRequest = typeof(OracleService).GetMethod("ProcessRequestAsync", flags)!;
        await (Task)processRequest.Invoke(oracle, [snapshot, request, CancellationToken.None])!;

        var pendingQueue = (IDictionary)typeof(OracleService).GetField("pendingQueue", flags)!.GetValue(oracle)!;
        Assert.IsTrue(pendingQueue.Contains(1UL));
        var taskObj = pendingQueue[1UL]!;
        var tx = (Transaction)taskObj.GetType().GetField("Tx")!.GetValue(taskObj)!;
        var attr = tx.GetAttribute<OracleResponse>();
        Assert.IsNotNull(attr);
        Assert.AreEqual(expectedCode, attr.Code);
        CollectionAssert.AreEqual(expectedResult.ToStrictUtf8Bytes(), attr.Result.ToArray());
    }

    [TestMethod]
    public async Task ProcessUrlAsync_RejectsInvalidUrlAndUnknownProtocol()
    {
        using var oracle = new OracleService();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var processUrl = typeof(OracleService).GetMethod("ProcessUrlAsync", flags)!;
        var (badUriCode, _, _, _) = await (Task<(OracleResponseCode, byte[], string, IOracleProtocol)>)processUrl.Invoke(oracle, ["://bad", CancellationToken.None])!;
        Assert.AreEqual(OracleResponseCode.Error, badUriCode);
        var (badProtoCode, _, _, _) = await (Task<(OracleResponseCode, byte[], string, IOracleProtocol)>)processUrl.Invoke(oracle, ["ftp://example.invalid/data", CancellationToken.None])!;
        Assert.AreEqual(OracleResponseCode.ProtocolNotSupported, badProtoCode);
    }

    private static void StopOracle(OracleService oracle)
    {
        oracle.OnStop();
    }

    private sealed class RawBytesProtocol : IOracleProtocol
    {
        public byte[] ResponseBytes { get; init; } = [];

        public void Configure()
        {
        }

        public void Dispose()
        {
        }

        public Task<(OracleResponseCode, string)> ProcessAsync(Uri uri, CancellationToken cancellation)
            => throw new NotSupportedException();

        public Task<(OracleResponseCode Code, byte[] Data, string LogData)> ProcessBytesAsync(Uri uri, CancellationToken cancellation)
            => Task.FromResult((OracleResponseCode.Success, ResponseBytes, $"<stackitem:{ResponseBytes.Length} bytes>"));

        public byte[] Filter(byte[] data, string filterArgs)
            => string.IsNullOrEmpty(filterArgs) ? data : throw new InvalidOperationException("Filter not supported.");
    }

    private sealed class TrackingProtocol : IOracleProtocol
    {
        public bool Disposed { get; private set; }
        public string ResponseBody { get; init; } = string.Empty;

        public void Configure()
        {
        }

        public void Dispose()
        {
            Disposed = true;
        }

        public Task<(OracleResponseCode, string)> ProcessAsync(Uri uri, CancellationToken cancellation)
        {
            return Task.FromResult((OracleResponseCode.Success, ResponseBody));
        }
    }
}
