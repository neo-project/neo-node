// Copyright (C) 2015-2027 The Neo Project.
//
// RpcServer.Wallet.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Akka.Actor;
using Neo.Cryptography;
using Neo.Extensions;
using Neo.Json;
using Neo.Ledger;
using Neo.Network.P2P;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.RpcServer.Model;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using Neo.Wallets.NEP6;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using static Neo.SmartContract.Helper;
using Address = Neo.Plugins.RpcServer.Model.Address;
using ECCurve = Neo.Cryptography.ECC.ECCurve;
using ECPoint = Neo.Cryptography.ECC.ECPoint;
using Helper = Neo.Wallets.Helper;

namespace Neo.Plugins.RpcServer;

partial class RpcServer
{
    protected internal Wallet? wallet;

    /// <summary>
    /// Checks if a wallet is open and throws an error if not.
    /// </summary>
    private Wallet CheckWallet()
    {
        return wallet.NotNull_Or(RpcError.NoOpenedWallet);
    }

    /// <summary>
    /// Closes the currently opened wallet.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "closewallet", "params": []}</code>
    /// <para>Response format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "result": true}</code>
    /// </summary>
    /// <returns>Returns true if the wallet was successfully closed.</returns>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken CloseWallet()
    {
        wallet = null;
        return true;
    }

    /// <summary>
    /// Exports the private key of a specified address.
    /// <para>Request format:</para>
    /// <code>
    /// {"jsonrpc": "2.0", "id": 1, "method": "dumpprivkey", "params": ["An UInt160 or Base58Check address"]}
    /// </code>
    /// <para>Response format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "result": "A WIF-encoded private key as a string"}</code>
    /// </summary>
    /// <param name="address">The address(UInt160 or Base58Check address) to export the private key for.</param>
    /// <returns>The exported private key as a string.</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open or the address is invalid.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken DumpPrivKey(Address address)
    {
        return CheckWallet().GetAccount(address.ScriptHash)
            .NotNull_Or(RpcError.UnknownAccount.WithData($"{address.ScriptHash}"))
            .GetKey()
            .NotNull_Or(RpcError.UnknownAccount.WithData($"{address.ScriptHash}"))
            .Export();
    }

    /// <summary>
    /// Creates a new address in the wallet.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "getnewaddress", "params": []}</code>
    /// <para>Response format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "result": "The newly created Base58Check address"}</code>
    /// </summary>
    /// <returns>The newly created address as a string.</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken GetNewAddress()
    {
        var wallet = CheckWallet();
        var account = wallet.CreateAccount();
        if (wallet is NEP6Wallet nep6)
            nep6.Save();
        return account.Address;
    }

    /// <summary>
    /// Gets the balance of a specified asset in the wallet.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "getwalletbalance", "params": ["0x...40 hex digits..."]}</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {"balance": "0"}
    /// }</code>
    /// <para>
    /// The parameter is the asset contract hash. <c>balance</c> is the wallet's
    /// available amount in the asset's smallest unit, encoded as a decimal string.
    /// </para>
    /// </summary>
    /// <param name="assetId">The asset contract hash as an <see cref="UInt160"/>.</param>
    /// <returns>A JSON object containing the balance of the specified asset.</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open or the asset ID is invalid.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken GetWalletBalance(UInt160 assetId)
    {
        var balance = CheckWallet().GetAvailable(system.StoreView, assetId).Value;
        return new JObject { ["balance"] = balance.ToString() };
    }

    /// <summary>
    /// Gets the amount of unclaimed GAS in the wallet.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "getwalletunclaimedgas", "params": []}</code>
    /// <para>Response format:</para>
    /// <code>
    /// {"jsonrpc": "2.0", "id": 1, "result": "The amount of unclaimed GAS(an integer number in string)"}
    /// </code>
    /// </summary>
    /// <returns>The amount of unclaimed GAS(an integer number in string).</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken GetWalletUnclaimedGas()
    {
        var wallet = CheckWallet();
        // Datoshi is the smallest unit of GAS, 1 GAS = 10^8 Datoshi
        var datoshi = BigInteger.Zero;
        using (var snapshot = system.GetSnapshotCache())
        {
            using var engine = ApplicationEngine.Create(TriggerType.Application, null, snapshot, settings: system.Settings);
            uint height = NativeContract.Ledger.CurrentIndex(snapshot) + 1;
            foreach (var account in wallet.GetAccounts().Select(p => p.ScriptHash))
                datoshi += NativeContract.NEO.UnclaimedGas(engine, account, height);
        }
        return datoshi.ToString();
    }

    /// <summary>
    /// Imports a private key into the wallet.
    /// <para>Request format:</para>
    /// <code>
    /// {"jsonrpc": "2.0", "id": 1, "method": "importprivkey", "params": ["A WIF-encoded private key"]}
    /// </code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {"address": "The Base58Check address", "haskey": true, "label": "The label", "watchonly": false}
    /// }</code>
    /// </summary>
    /// <param name="privkey">The WIF-encoded private key to import.</param>
    /// <returns>A JSON object containing information about the imported account.</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open or the private key is invalid.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken ImportPrivKey(string privkey)
    {
        var wallet = CheckWallet();
        var account = wallet.Import(privkey);
        if (wallet is NEP6Wallet nep6wallet)
            nep6wallet.Save();
        return new JObject
        {
            ["address"] = account.Address,
            ["haskey"] = account.HasKey,
            ["label"] = account.Label,
            ["watchonly"] = account.WatchOnly
        };
    }

    /// <summary>
    /// Calculates the network fee for a given transaction.
    /// <para>Request format:</para>
    /// <code>
    /// {"jsonrpc": "2.0", "id": 1, "method": "calculatenetworkfee", "params": ["A Base64-encoded transaction"]}
    /// </code>
    /// <para>Response format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "result": {"networkfee": "The network fee(an integer number in string)"}}</code>
    /// </summary>
    /// <param name="tx">The raw transaction to calculate the network fee for.</param>
    /// <returns>A JSON object containing the calculated network fee.</returns>
    /// <exception cref="RpcException">Thrown when the input parameters are invalid or the transaction is malformed.</exception>
    [RpcMethod]
    protected internal virtual JToken CalculateNetworkFee(byte[] tx)
    {
        var transaction = Result.Ok_Or(() => tx.AsSerializable<Transaction>(), RpcErrorFactory.InvalidParams("Invalid tx."));
        var networkfee = Helper.CalculateNetworkFee(transaction, system.StoreView, system.Settings, wallet);
        return new JObject { ["networkfee"] = networkfee.ToString() };
    }

    /// <summary>
    /// Lists all addresses in the wallet.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "listaddress", "params": []}</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": [{"address": "address", "haskey": true, "label": "label", "watchonly": false} ]
    /// }</code>
    /// </summary>
    /// <returns>An array of JSON objects, each containing information about an address in the wallet.</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken ListAddress()
    {
        return CheckWallet().GetAccounts().Select(p =>
        {
            return new JObject
            {
                ["address"] = p.Address,
                ["haskey"] = p.HasKey,
                ["label"] = p.Label,
                ["watchonly"] = p.WatchOnly
            };
        }).ToArray();
    }

    /// <summary>
    /// Opens a wallet file.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "openwallet", "params": ["path", "password"]}</code>
    /// <para>Response format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "result": true}</code>
    /// </summary>
    /// <param name="path">The path to the wallet file.</param>
    /// <param name="password">The password to open the wallet.</param>
    /// <returns>Returns true if the wallet was successfully opened.</returns>
    /// <exception cref="RpcException">
    /// Thrown when the wallet file is not found, the wallet is not supported, or the password is invalid.
    /// </exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken OpenWallet(string path, string password)
    {
        File.Exists(path).True_Or(RpcError.WalletNotFound);
        try
        {
            wallet = Wallet.Open(path, password, system.Settings).NotNull_Or(RpcError.WalletNotSupported);
        }
        catch (InvalidOperationException)
        {
            throw new RpcException(RpcError.WalletNotSupported.WithData("Invalid password."));
        }
        catch (Exception)
        {
            throw new RpcException(RpcError.WalletNotSupported);
        }

        return true;
    }

    /// <summary>
    /// Signs a message with all standard accounts in the opened wallet.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "signmsg", "params": ["message", false]}</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "curve": "secp256r1",
    ///     "algorithm": "payload = 010001f0 + VarBytes(Salt + Message) + 0000",
    ///     "mode": "Sign(payload)",
    ///     "payload": "...lower-case hex...",
    ///     "signatures": [{
    ///       "address": "N...",
    ///       "publickey": "02...66 hex digits...",
    ///       "signature": "...lower-case hex...",
    ///       "salt": "...32 lower-case hex digits..."
    ///     }]
    ///   }
    /// }</code>
    /// <para>
    /// When replay-avoid mode is enabled, <c>mode</c> is
    /// <c>Sign(SHA256(network || Hash256(payload)))</c>.
    /// </para>
    /// </summary>
    /// <param name="message">The message to sign.</param>
    /// <param name="avoidSignatureReplay">Whether to sign with replay-avoid mode.</param>
    /// <returns>A JSON object that contains payload metadata and signatures.</returns>
    [RpcMethod(Name = "signmsg", RequiresAuthentication = true)]
    protected internal virtual JToken SignMsg(string message, bool avoidSignatureReplay = false)
    {
        var wallet = CheckWallet();
        if (message is null) throw new RpcException(RpcErrorFactory.InvalidParams("Null message"));

        var saltBytes = RandomNumberGenerator.GetBytes(16);
        var saltHex = Convert.ToHexStringLower(saltBytes);

        var paramBytes = Encoding.UTF8.GetBytes(saltHex + message);
        byte[] payload;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
        {
            w.Write((byte)0x01);
            w.Write((byte)0x00);
            w.Write((byte)0x01);
            w.Write((byte)0xF0);
            w.WriteVarBytes(paramBytes);
            w.Write((ushort)0);
            w.Flush();
            payload = ms.ToArray();
        }

        var signData = payload;
        if (avoidSignatureReplay)
        {
            var hash = new UInt256(Crypto.Hash256(payload));
            signData = hash.GetSignData(system.Settings.Network);
        }

        var signatures = wallet.GetAccounts()
            .Where(p => p.HasKey && p.Contract != null && !IsMultiSigContract(p.Contract.Script))
            .Select(p =>
            {
                var key = p.GetKey()!;
                var signature = Crypto.Sign(signData, key.PrivateKey, ECCurve.Secp256r1);
                return (JToken)new JObject
                {
                    ["address"] = p.Address,
                    ["publickey"] = key.PublicKey.EncodePoint(true).ToHexString(),
                    ["signature"] = signature.ToHexString(),
                    ["salt"] = saltHex
                };
            }).ToArray();

        return new JObject
        {
            ["curve"] = "secp256r1",
            ["algorithm"] = "payload = 010001f0 + VarBytes(Salt + Message) + 0000",
            ["mode"] = avoidSignatureReplay ? "Sign(SHA256(network || Hash256(payload)))" : "Sign(payload)",
            ["payload"] = payload.ToHexString(),
            ["signatures"] = new JArray(signatures)
        };
    }

    /// <summary>
    /// Verifies a message signature generated by signmsg.
    /// <para>Request format:</para>
    /// <code>{"jsonrpc": "2.0", "id": 1, "method": "verifymsg", "params": ["message", "signatureHex", "publicKeyHex", "saltHex", false]}</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "address": "N...",
    ///     "publickey": "02...66 hex digits...",
    ///     "signature": "...hex...",
    ///     "salt": "...lower-case hex...",
    ///     "status": "Valid"
    ///   }
    /// }</code>
    /// <para><c>status</c> is exactly <c>Valid</c> or <c>Invalid</c>.</para>
    /// </summary>
    /// <param name="message">The original message that was signed.</param>
    /// <param name="signature">The signature in hex format.</param>
    /// <param name="publicKey">The compressed public key in hex format.</param>
    /// <param name="salt">The salt in hex format.</param>
    /// <param name="avoidSignatureReplay">Whether replay-avoid mode was used during signing.</param>
    /// <returns>A JSON object with verification result and metadata.</returns>
    [RpcMethod(Name = "verifymsg")]
    protected internal virtual JToken VerifyMsg(string message, string signature, string publicKey, string salt, bool avoidSignatureReplay = false)
    {
        if (message is null) throw new RpcException(RpcErrorFactory.InvalidParams("Null message"));

        if (!ECPoint.TryParse(publicKey, ECCurve.Secp256r1, out var pubKey))
            throw new RpcException(RpcErrorFactory.InvalidParams("Invalid public key format"));

        byte[] signatureBytes;
        try
        {
            signatureBytes = signature.HexToBytes();
        }
        catch
        {
            throw new RpcException(RpcErrorFactory.InvalidParams("Invalid signature format (must be hex string)"));
        }

        if (string.IsNullOrEmpty(salt))
            throw new RpcException(RpcErrorFactory.InvalidParams("Salt cannot be empty"));

        var saltHex = salt.ToLowerInvariant();
        var paramBytes = Encoding.UTF8.GetBytes(saltHex + message);
        byte[] payload;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
        {
            w.Write((byte)0x01);
            w.Write((byte)0x00);
            w.Write((byte)0x01);
            w.Write((byte)0xF0);
            w.WriteVarBytes(paramBytes);
            w.Write((ushort)0);
            w.Flush();
            payload = ms.ToArray();
        }

        var signData = payload;
        if (avoidSignatureReplay)
        {
            var hash = new UInt256(Crypto.Hash256(payload));
            signData = hash.GetSignData(system.Settings.Network);
        }

        var isValid = Crypto.VerifySignature(signData, signatureBytes, pubKey);
        var address = Contract.CreateSignatureContract(pubKey).ScriptHash.ToAddress(system.Settings.AddressVersion);

        return new JObject
        {
            ["address"] = address,
            ["publickey"] = pubKey.EncodePoint(true).ToHexString(),
            ["signature"] = signature,
            ["salt"] = saltHex,
            ["status"] = isValid ? "Valid" : "Invalid"
        };
    }

    /// <summary>
    /// Processes the result of an invocation with wallet for signing.
    /// </summary>
    /// <param name="result">The result object to process.</param>
    /// <param name="script">The script to process.</param>
    /// <param name="signers">Optional signers for the transaction.</param>
    private void ProcessInvokeWithWallet(JObject result, byte[] script, Signer[]? signers = null)
    {
        if (string.IsNullOrEmpty(settings.RpcUser) || wallet == null || signers == null || signers.Length == 0) return;

        var sender = signers[0].Account;
        Transaction tx;
        try
        {
            tx = wallet.MakeTransaction(system.StoreView, script, sender, signers, maxGas: settings.MaxGasInvoke);
        }
        catch (Exception e)
        {
            result["exception"] = GetExceptionMessage(e);
            return;
        }

        var context = new ContractParametersContext(system.StoreView, tx, system.Settings.Network);
        wallet.Sign(context);
        if (context.Completed)
        {
            tx.Witnesses = context.GetWitnesses();
            result["tx"] = Convert.ToBase64String(tx.ToArray());
        }
        else
        {
            result["pendingsignature"] = context.ToJson();
        }
    }

    /// <summary>
    /// Transfers an asset from a specific address to another address.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "sendfrom",
    ///   "params": [
    ///     "0x...40 hex digits...",
    ///     "N...",
    ///     "N...",
    ///     "1.25",
    ///     ["N..."]
    ///   ]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "hash": "The tx hash(UInt256)", // The hash of the transaction
    ///     "size": 272, // The size of the tx
    ///     "version": 0, // The version of the tx
    ///     "nonce": 1553700339, // The nonce of the tx
    ///     "sender": "The Base58Check address", // The sender of the tx
    ///     "sysfee": "100000000", // The system fee of the tx
    ///     "netfee": "1272390", // The network fee of the tx
    ///     "validuntilblock": 2105487, // The valid until block of the tx
    ///     "attributes": [], // The attributes of the tx
    ///     "signers": [{"account": "The UInt160 address", "scopes": "CalledByEntry"}], // The signers of the tx
    ///     "script": "A Base64-encoded script",
    ///     "witnesses": [{"invocation": "A Base64-encoded string", "verification": "A Base64-encoded string"}] // The witnesses of the tx
    ///   }
    /// }</code>
    /// <para>
    /// The request value is a full verbose transaction object only when the wallet
    /// completes every signature. Otherwise, <c>result</c> is an incomplete
    /// <see cref="ContractParametersContext"/> JSON object. The amount must be a
    /// positive decimal string in whole asset units.
    /// </para>
    /// </summary>
    /// <param name="assetId">The asset contract hash.</param>
    /// <param name="from">The source address as an <see cref="UInt160"/> or Base58Check address.</param>
    /// <param name="to">The destination address as an <see cref="UInt160"/> or Base58Check address.</param>
    /// <param name="amount">A positive decimal amount in whole asset units.</param>
    /// <param name="signers">An array of signers, each containing: The address of the signer as a string.</param>
    /// <returns>The verbose transaction if all signatures are available, or the
    /// incomplete signature context otherwise.</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open, parameters are invalid, or there are insufficient funds.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken SendFrom(UInt160 assetId, Address from, Address to, string amount, Address[]? signers = null)
    {
        var wallet = CheckWallet();

        using var snapshot = system.GetSnapshotCache();
        var descriptor = new AssetDescriptor(snapshot, system.Settings, assetId);

        var amountDecimal = new BigDecimal(BigInteger.Parse(amount), descriptor.Decimals);
        (amountDecimal.Sign > 0).True_Or(RpcErrorFactory.InvalidParams("Amount can't be negative."));

        var callSigners = signers?.ToSigners(WitnessScope.CalledByEntry);
        var transfer = new TransferOutput { AssetId = assetId, Value = amountDecimal, ScriptHash = to.ScriptHash };
        var tx = Result.Ok_Or(() => wallet.MakeTransaction(snapshot, [transfer], from.ScriptHash, callSigners),
            RpcError.InvalidRequest.WithData("Can not process this request.")).NotNull_Or(RpcError.InsufficientFunds);

        var transContext = new ContractParametersContext(snapshot, tx, system.Settings.Network);
        wallet.Sign(transContext);

        if (!transContext.Completed) return transContext.ToJson();

        tx.Witnesses = transContext.GetWitnesses();
        return SignAndRelay(snapshot, tx);
    }

    /// <summary>
    /// Transfers assets to multiple addresses.
    /// <para>Request format:</para>
    /// <code>{
    ///  "jsonrpc": "2.0",
    ///  "id": 1,
    ///  "method": "sendmany",
    ///  "params": [
    ///     "N...from...",
    ///     [{"asset": "0x...40 hex digits...", "value": "1.25", "address": "N...to..."}],
    ///     ["N...signer..."]
    ///   ]
    /// }</code>
    /// <para>Response format:</para>
    /// <code> {
    ///  "jsonrpc": "2.0", 
    ///  "id": 1, 
    ///   "result": {
    ///     "hash": "The tx hash(UInt256)", // The hash of the transaction
    ///     "size": 483, // The size of the tx
    ///     "version": 0, // The version of the tx
    ///     "nonce": 34429660, // The nonce of the tx
    ///     "sender": "The Base58Check address", // The sender of the tx
    ///     "sysfee": "100000000", // The system fee of the tx
    ///     "netfee": "2483780", // The network fee of the tx
    ///     "validuntilblock": 2105494, // The valid until block of the tx
    ///     "attributes": [], // The attributes of the tx
    ///     "signers": [{"account": "The UInt160 address", "scopes": "CalledByEntry"}], // The signers of the tx
    ///     "script": "A Base64-encoded script",
    ///     "witnesses": [{"invocation": "A Base64-encoded string", "verification": "A Base64-encoded string" }] // The witnesses of the tx
    ///   }
    /// }</code>
    /// <para>
    /// The first element is an optional source <c>Address</c>. The next element
    /// is a non-empty transfer array. An optional following element is an array
    /// of signer addresses. All <c>value</c> fields must be positive decimal
    /// strings in whole asset units.
    /// </para>
    /// <para>
    /// The response <c>result</c> is a verbose transaction when all signatures
    /// are available, or an incomplete <see cref="ContractParametersContext"/>
    /// JSON object otherwise.
    /// </para>
    /// </summary>
    /// <param name="_params">
    /// An array containing the following elements:
    /// An array containing:
    /// [0] (optional): The source address.
    /// [next]: A non-empty array of transfer objects, each containing
    /// <c>asset</c> (UInt160), <c>value</c> (decimal string), and
    /// <c>address</c> (UInt160 or Base58Check address).
    /// [next, optional]: An array of signer addresses.
    /// </param>
    /// <returns>
    /// If the transaction is successfully created and all signatures are present:
    ///     Returns a JSON object representing the transaction.
    /// If not all signatures are present:
    ///     Returns a JSON object representing the contract parameters that need to be signed.
    /// </returns>
    /// <exception cref="RpcException">
    /// Thrown when:
    /// - No wallet is open.
    /// - The 'to' parameter is invalid or empty.
    /// - Any of the asset IDs are invalid.
    /// - Any of the amounts are negative or invalid.
    /// - Any of the addresses are invalid.
    /// - There are insufficient funds for the transfer.
    /// - The network fee exceeds the maximum allowed fee.
    /// </exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken SendMany(JArray _params)
    {
        var wallet = CheckWallet();

        int toStart = 0;
        var addressVersion = system.Settings.AddressVersion;
        UInt160? from = null;
        if (_params[0] is JString)
        {
            from = _params[0]!.AsString().AddressToScriptHash(addressVersion);
            toStart = 1;
        }

        JArray to = Result.Ok_Or(() => (JArray)_params[toStart]!, RpcError.InvalidParams.WithData($"Invalid 'to' parameter: {_params[toStart]}"));
        (to.Count != 0).True_Or(RpcErrorFactory.InvalidParams("Argument 'to' can't be empty."));

        var signers = _params.Count >= toStart + 2 && _params[toStart + 1] is not null
            ? _params[toStart + 1]!.ToAddresses(addressVersion).ToSigners(WitnessScope.CalledByEntry)
            : null;

        var outputs = new TransferOutput[to.Count];
        using var snapshot = system.GetSnapshotCache();
        for (int i = 0; i < to.Count; i++)
        {
            var item = to[i].NotNull_Or(RpcErrorFactory.InvalidParams($"Invalid 'to' parameter at {i}."));
            var asset = item["asset"].NotNull_Or(RpcErrorFactory.InvalidParams($"no 'asset' parameter at 'to[{i}]'."));
            var value = item["value"].NotNull_Or(RpcErrorFactory.InvalidParams($"no 'value' parameter at 'to[{i}]'."));
            var address = item["address"].NotNull_Or(RpcErrorFactory.InvalidParams($"no 'address' parameter at 'to[{i}]'."));

            var assetId = UInt160.Parse(asset.AsString());
            var descriptor = new AssetDescriptor(snapshot, system.Settings, assetId);
            outputs[i] = new TransferOutput
            {
                AssetId = assetId,
                Value = new BigDecimal(BigInteger.Parse(value.AsString()), descriptor.Decimals),
                ScriptHash = address.AsString().AddressToScriptHash(system.Settings.AddressVersion)
            };
            (outputs[i].Value.Sign > 0).True_Or(RpcErrorFactory.InvalidParams($"Amount of '{assetId}' can't be negative."));
        }

        var tx = wallet.MakeTransaction(snapshot, outputs, from, signers).NotNull_Or(RpcError.InsufficientFunds);
        var transContext = new ContractParametersContext(snapshot, tx, system.Settings.Network);
        wallet.Sign(transContext);

        if (!transContext.Completed) return transContext.ToJson();

        tx.Witnesses = transContext.GetWitnesses();
        return SignAndRelay(snapshot, tx);
    }

    /// <summary>
    /// Transfers an asset to a specific address.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "sendtoaddress",
    ///   "params": ["0x...40 hex digits...", "N...", "1.25"]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "hash": "The tx hash(UInt256)", // The hash of the transaction
    ///     "size": 483, // The size of the tx
    ///     "version": 0, // The version of the tx
    ///     "nonce": 34429660, // The nonce of the tx
    ///     "sender": "The Base58Check address", // The sender of the tx
    ///     "sysfee": "100000000", // The system fee of the tx
    ///     "netfee": "2483780", // The network fee of the tx
    ///     "validuntilblock": 2105494, // The valid until block of the tx
    ///     "attributes": [], // The attributes of the tx
    ///     "signers": [{"account": "The UInt160 address", "scopes": "CalledByEntry"}], // The signers of the tx
    ///     "script": "A Base64-encoded script",
    ///     "witnesses": [{"invocation": "A Base64-encoded string", "verification": "A Base64-encoded string"}] // The witnesses of the tx
    ///   }
    /// }</code>
    /// <para>
    /// The response <c>result</c> is a verbose transaction when all signatures
    /// are available, or an incomplete <see cref="ContractParametersContext"/>
    /// JSON object otherwise. The amount must be a positive decimal string in
    /// whole asset units.
    /// </para>
    /// </summary>
    /// <param name="assetId">The asset ID as a string.</param>
    /// <param name="to">The destination address as an <see cref="UInt160"/> or Base58Check address.</param>
    /// <param name="amount">A positive decimal amount in whole asset units.</param>
    /// <returns>The verbose transaction if all signatures are available, or the
    /// incomplete signature context otherwise.</returns>
    /// <exception cref="RpcException">Thrown when no wallet is open, parameters are invalid, or there are insufficient funds.</exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken SendToAddress(UInt160 assetId, Address to, string amount)
    {
        var wallet = CheckWallet();

        using var snapshot = system.GetSnapshotCache();
        var descriptor = new AssetDescriptor(snapshot, system.Settings, assetId);
        var amountDecimal = new BigDecimal(BigInteger.Parse(amount), descriptor.Decimals);
        (amountDecimal.Sign > 0).True_Or(RpcErrorFactory.InvalidParams("Amount can't be negative."));

        var tx = wallet.MakeTransaction(snapshot, [new() { AssetId = assetId, Value = amountDecimal, ScriptHash = to.ScriptHash }])
            .NotNull_Or(RpcError.InsufficientFunds);

        var transContext = new ContractParametersContext(snapshot, tx, system.Settings.Network);
        wallet.Sign(transContext);
        if (!transContext.Completed)
            return transContext.ToJson();

        tx.Witnesses = transContext.GetWitnesses();
        return SignAndRelay(snapshot, tx);
    }

    /// <summary>
    /// Signs a transaction <see cref="ContractParametersContext"/> JSON object using the currently opened wallet.
    /// This is the RPC equivalent of the CLI <c>sign &lt;json&gt;</c> command and is fully compatible
    /// with the JSON output produced by the CLI for incomplete (e.g. multi-signature) signature contexts:
    /// the JSON returned by the CLI can be passed directly as the parameter of this method, and
    /// the JSON returned by this method can be fed back into the CLI <c>sign</c> command on another node.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "sign",
    ///   "params": [{
    ///     "type": "Neo.Network.P2P.Payloads.Transaction",
    ///     "hash": "An UInt256 transaction hash",
    ///     "data": "A Base64-encoded serialized unsigned transaction",
    ///     "items": {
    ///       "0xScriptHash": {
    ///         "script": "A Base64-encoded verification script",
    ///         "parameters": [{ "type": "Signature", "value": null }],
    ///         "signatures": { "Hex public key": "A Base64-encoded signature" }
    ///       }
    ///     },
    ///     "network": 894710606
    ///   }]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": { /* The updated ContractParametersContext as JSON, possibly still incomplete */ }
    /// }</code>
    /// </summary>
    /// <param name="contextJson">The <see cref="ContractParametersContext"/> JSON object to sign.</param>
    /// <returns>The updated <see cref="ContractParametersContext"/> as a JSON object.</returns>
    /// <exception cref="RpcException">
    /// Thrown when no wallet is open, the JSON object is missing or malformed, the network of the
    /// context does not match the current network, or the wallet does not contain any matching
    /// private key for the given context.
    /// </exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken Sign(JObject contextJson)
    {
        var wallet = CheckWallet();
        contextJson.NotNull_Or(RpcErrorFactory.InvalidParams("You must input JSON object pending signature data."));

        ContractParametersContext context;
        try
        {
            context = ContractParametersContext.Parse(contextJson.ToString(), system.StoreView);
        }
        catch (Exception ex)
        {
            throw new RpcException(RpcErrorFactory.InvalidParams($"Invalid signature context: {ex.Message}"));
        }

        (context.Network == system.Settings.Network)
            .True_Or(RpcErrorFactory.InvalidParams($"Network mismatch. Expected {system.Settings.Network}, got {context.Network}."));

        wallet.Sign(context).True_Or(RpcErrorFactory.BadRequest("Non-existent private key in wallet."));

        return context.ToJson();
    }

    /// <summary>
    /// Cancels an unconfirmed transaction.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "canceltransaction",
    ///   "params": [
    ///     "0x...64 hex digits...",
    ///     ["N..."],
    ///     "0.001"
    ///    ]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "hash": "The tx hash(UInt256)", // The hash of the transaction
    ///     "size": 483, // The size of the tx
    ///     "version": 0, // The version of the tx
    ///     "nonce": 34429660, // The nonce of the tx
    ///     "sender": "The Base58Check address", // The sender of the tx
    ///     "sysfee": "100000000", // A integer number in string
    ///     "netfee": "2483780", // A integer number in string
    ///     "validuntilblock": 2105494, // The valid until block of the tx
    ///     "attributes": [], // The attributes of the tx
    ///     "signers": [{"account": "The UInt160 address", "scopes": "CalledByEntry"}], // The signers of the tx
    ///     "script": "A Base64-encoded script",
    ///     "witnesses": [{"invocation": "A Base64-encoded string", "verification": "A Base64-encoded string"}] // The witnesses of the tx
    ///   }
    /// }</code>
    /// <para>
    /// <c>signers</c> is required and must be non-empty. <c>extraFee</c> is an
    /// optional positive decimal GAS amount. The result is a verbose transaction
    /// when all signatures are available, or an incomplete
    /// <see cref="ContractParametersContext"/> JSON object otherwise.
    /// </para>
    /// </summary>
    /// <param name="txid">The transaction ID to cancel as a string.</param>
    /// <param name="signers">A required, non-empty array of signer addresses.</param>
    /// <param name="extraFee">An optional positive decimal GAS amount.</param>
    /// <returns>The details of the cancellation transaction.</returns>
    /// <exception cref="RpcException">
    /// Thrown when no wallet is open, the transaction is already confirmed, or there are insufficient funds for the cancellation fee.
    /// </exception>
    [RpcMethod(RequiresAuthentication = true)]
    protected internal virtual JToken CancelTransaction(UInt256 txid, Address[] signers, string? extraFee = null)
    {
        var wallet = CheckWallet();
        using var snapshot = system.GetSnapshotCache();

        NativeContract.Ledger.GetTransactionState(snapshot, txid)
            .Null_Or(RpcErrorFactory.AlreadyExists("This tx is already confirmed, can't be cancelled."));

        if (signers is null || signers.Length == 0) throw new RpcException(RpcErrorFactory.BadRequest("No signer."));

        var conflict = new TransactionAttribute[] { new Conflicts() { Hash = txid } };
        var noneSigners = signers.ToSigners(WitnessScope.None)!;
        var tx = new Transaction
        {
            Signers = noneSigners,
            Attributes = conflict,
            Witnesses = [],
        };

        tx = Result.Ok_Or(
            () => wallet.MakeTransaction(snapshot, new[] { (byte)OpCode.RET }, noneSigners[0].Account, noneSigners, conflict),
            RpcError.InsufficientFunds, true);
        if (system.MemPool.TryGetValue(txid, out var conflictTx))
        {
            tx.NetworkFee = Math.Max(tx.NetworkFee, conflictTx.NetworkFee) + 1;
        }
        else if (extraFee is not null)
        {
            var descriptor = new AssetDescriptor(snapshot, system.Settings, NativeContract.GAS.Hash);
            (BigDecimal.TryParse(extraFee, descriptor.Decimals, out var decimalExtraFee) && decimalExtraFee.Sign > 0)
                .True_Or(RpcErrorFactory.InvalidParams("Incorrect amount format."));

            tx.NetworkFee += (long)decimalExtraFee.Value;
        }
        return SignAndRelay(snapshot, tx);
    }

    /// <summary>
    /// Invokes the verify method of a contract.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "invokecontractverify",
    ///   "params": [
    ///     "The script hash(UInt160)",
    ///     [
    ///      { "type": "The type of the parameter", "value": "The value of the parameter" }
    ///      // ...
    ///     ], // The arguments as an array of ContractParameter JSON objects
    ///     [{
    ///       // The part of the Signer
    ///       "account": "An UInt160 or Base58Check address", // The account of the signer, required
    ///       "scopes": "WitnessScope", // WitnessScope, required
    ///       "allowedcontracts": ["UInt160 address"], // optional
    ///       "allowedgroups": ["PublicKey"], // ECPoint, i.e. ECC PublicKey, optional
    ///       "rules": [{"action": "WitnessRuleAction", "condition": {/*A json of WitnessCondition*/}}], // WitnessRule
    ///        // The part of the Witness, optional
    ///       "invocation": "A Base64-encoded string",
    ///       "verification": "A Base64-encoded string"
    ///     }], // A JSON array of signers and witnesses, optional
    ///   ]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "script": "A Base64-encoded string",
    ///     "state": "A string of VMState",
    ///     "gasconsumed": "An integer number in string",
    ///     "exception": null,
    ///     "stack": [{"type": "The stack item type", "value": "The stack item value"}]
    ///   }
    /// }</code>
    /// <para>
    /// <c>exception</c> is always present and is usually <c>null</c>.
    /// <c>stack</c> is always an array. The contract's <c>verify</c> method must
    /// exist for the supplied argument count and return <c>Boolean</c>.
    /// </para>
    /// </summary>
    /// <param name="scriptHash">The script hash as a string.</param>
    /// <param name="args">The arguments as an array of ContractParameter JSON objects.</param>
    /// <param name="signersAndWitnesses">The JSON array of signers and witnesses<see cref="ParameterConverter.ToSignersAndWitnesses"/>. Optional.</param>
    /// <returns>A JSON object containing the result of the verification.</returns>
    /// <exception cref="RpcException">
    /// Thrown when the script hash is invalid, the contract is not found, or the verification fails.
    /// </exception>
    [RpcMethod]
    protected internal virtual JToken InvokeContractVerify(UInt160 scriptHash,
        ContractParameter[]? args = null, SignersAndWitnesses signersAndWitnesses = default)
    {
        args ??= [];
        var (signers, witnesses) = signersAndWitnesses;
        return GetVerificationResult(scriptHash, args, signers, witnesses);
    }

    /// <summary>
    /// Gets the result of the contract verification.
    /// </summary>
    /// <param name="scriptHash">The script hash of the contract.</param>
    /// <param name="args">The contract parameters.</param>
    /// <param name="signers">Optional signers for the verification.</param>
    /// <param name="witnesses">Optional witnesses for the verification.</param>
    /// <returns>A JSON object containing the verification result.</returns>
    private JObject GetVerificationResult(UInt160 scriptHash, ContractParameter[] args, Signer[]? signers = null, Witness[]? witnesses = null)
    {
        using var snapshot = system.GetSnapshotCache();
        var contract = NativeContract.ContractManagement.GetContract(snapshot, scriptHash)
            .NotNull_Or(RpcError.UnknownContract);

        var md = contract.Manifest.Abi.GetMethod(ContractBasicMethod.Verify, args.Length)
            .NotNull_Or(RpcErrorFactory.InvalidContractVerification(contract.Hash, args.Length));

        (md.ReturnType == ContractParameterType.Boolean)
            .True_Or(RpcErrorFactory.InvalidContractVerification("The verify method doesn't return boolean value."));

        var tx = new Transaction
        {
            Signers = signers ?? [new() { Account = scriptHash }],
            Attributes = [],
            Witnesses = witnesses ?? [],
            Script = new[] { (byte)OpCode.RET }
        };

        using var engine = ApplicationEngine.Create(TriggerType.Verification, tx, snapshot.CloneCache(), settings: system.Settings);
        engine.LoadContract(contract, md, CallFlags.ReadOnly);

        var invocationScript = Array.Empty<byte>();
        if (args.Length > 0)
        {
            using ScriptBuilder sb = new();
            for (int i = args.Length - 1; i >= 0; i--)
                sb.EmitPush(args[i]);

            invocationScript = sb.ToArray();
            tx.Witnesses ??= [new() { InvocationScript = invocationScript }];
            engine.LoadScript(new Script(invocationScript), configureState: p => p.CallFlags = CallFlags.None);
        }

        var json = new JObject()
        {
            ["script"] = Convert.ToBase64String(invocationScript),
            ["state"] = engine.Execute(),
            // Gas consumed in the unit of datoshi, 1 GAS = 1e8 datoshi
            ["gasconsumed"] = engine.FeeConsumed.ToString(),
            ["exception"] = GetExceptionMessage(engine.FaultException)
        };

        // A stack item that cannot be serialized must not turn a successful execution into a failure.
        json["stack"] = InvokeResultJsonSerializer.ToJsonArray(engine.ResultStack, settings.MaxStackSize);
        return json;
    }

    /// <summary>
    /// Signs and relays a transaction.
    /// </summary>
    /// <param name="snapshot">The data snapshot.</param>
    /// <param name="tx">The transaction to sign and relay.</param>
    /// <returns>
    /// On success, a JSON object containing the full transaction details.
    /// If the wallet could not complete the signature, the partial <see cref="ContractParametersContext"/> JSON.
    /// </returns>
    /// <exception cref="RpcException">
    /// Thrown when the blockchain rejects the relay (e.g. <see cref="VerifyResult.NotYetValid"/>,
    /// <see cref="VerifyResult.Expired"/>, <see cref="VerifyResult.PolicyFail"/>, ...). This keeps wallet
    /// RPCs consistent with <c>sendrawtransaction</c>/<c>submitblock</c>, which also surface relay failures
    /// to the caller instead of silently returning a "successful" payload.
    /// </exception>
    private JObject SignAndRelay(DataCache snapshot, Transaction tx)
    {
        var wallet = CheckWallet();
        var context = new ContractParametersContext(snapshot, tx, system.Settings.Network);
        wallet.Sign(context);
        if (!context.Completed)
            return context.ToJson();

        tx.Witnesses = context.GetWitnesses();

        // Align with MakeTransaction, calculatenetworkfee RPC, and on-chain verification.
        var calculatedFee = tx.CalculateNetworkFee(snapshot, system.Settings, wallet);
        if (calculatedFee > tx.NetworkFee)
        {
            tx.NetworkFee = calculatedFee;
            context = new ContractParametersContext(snapshot, tx, system.Settings.Network);
            wallet.Sign(context);
            if (!context.Completed)
                return context.ToJson();
            tx.Witnesses = context.GetWitnesses();
        }

        if (NativeContract.GAS.BalanceOf(snapshot, tx.Sender) < tx.SystemFee + tx.NetworkFee)
            throw new RpcException(RpcError.InsufficientFunds);

        if (tx.NetworkFee > settings.MaxFee)
            throw new RpcException(RpcError.WalletFeeLimit);

        var relayResult = system.Blockchain.Ask<Blockchain.RelayResult>(tx, TimeSpan.FromSeconds(30)).Result;
        // GetRelayResult throws RpcException for any non-Succeed reason; its JObject return value
        // (only { "hash": ... }) is discarded because wallet RPCs return the full tx JSON.
        GetRelayResult(relayResult.Result, tx.Hash);
        return tx.ToJson(system.Settings);
    }
}
