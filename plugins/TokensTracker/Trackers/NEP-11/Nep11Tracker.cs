// Copyright (C) 2015-2026 The Neo Project.
//
// Nep11Tracker.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Json;
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.RpcServer;
using Neo.Plugins.RpcServer.Model;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.VM.Types;
using Neo.Wallets;
using System.Numerics;
using Array = Neo.VM.Types.Array;

namespace Neo.Plugins.Trackers.NEP_11;

class Nep11Tracker : TrackerBase
{
    private const byte Nep11BalancePrefix = 0xf8;
    private const byte Nep11TransferSentPrefix = 0xf9;
    private const byte Nep11TransferReceivedPrefix = 0xfa;
    private uint _currentHeight;
    private Block? _currentBlock;
    private readonly HashSet<string> _properties = new()
    {
        "name",
        "description",
        "image",
        "tokenURI"
    };

    public override string TrackName => nameof(Nep11Tracker);

    public Nep11Tracker(IStore db, uint maxResult, bool shouldRecordHistory, NeoSystem system)
        : base(db, maxResult, shouldRecordHistory, system) { }

    public override void OnPersist(NeoSystem system, Block block, DataCache snapshot, IReadOnlyList<Blockchain.ApplicationExecuted> applicationExecutedList)
    {
        _currentBlock = block;
        _currentHeight = block.Index;
        uint nep11TransferIndex = 0;
        List<TransferRecord> transfers = new();
        foreach (Blockchain.ApplicationExecuted appExecuted in applicationExecutedList)
        {
            // Executions that fault won't modify storage, so we can skip them.
            if (appExecuted.VMState.HasFlag(VMState.FAULT)) continue;
            foreach (var notifyEventArgs in appExecuted.Notifications)
            {
                if (notifyEventArgs.EventName != "Transfer" || notifyEventArgs?.State is not Array stateItems ||
                    stateItems.Count == 0)
                    continue;
                var contract = NativeContract.ContractManagement.GetContract(snapshot, notifyEventArgs.ScriptHash);
                if (contract?.Manifest.SupportedStandards.Contains("NEP-11") == true)
                {
                    try
                    {
                        HandleNotificationNep11(notifyEventArgs.ScriptContainer, notifyEventArgs.ScriptHash, stateItems, transfers, ref nep11TransferIndex);
                    }
                    catch (Exception ex)
                    {
                        TokensTracker.PluginLogger?.Error(ex, "Error handling NEP-11 notification");
                    }
                }

            }
        }

        // update nep11 balance
        var contracts = new Dictionary<UInt160, (bool isDivisible, ContractState state)>();
        foreach (var transferRecord in transfers)
        {
            if (!contracts.ContainsKey(transferRecord.asset))
            {
                var state = NativeContract.ContractManagement.GetContract(snapshot, transferRecord.asset)!;
                var balanceMethod = state.Manifest.Abi.GetMethod("balanceOf", 1);
                var balanceMethod2 = state.Manifest.Abi.GetMethod("balanceOf", 2);
                if (balanceMethod is null && balanceMethod2 is null)
                {
                    TokensTracker.PluginLogger?.Warning("{Hash} is not nft!", state.Hash);
                    continue;
                }

                var isDivisible = balanceMethod2 is not null;
                contracts[transferRecord.asset] = (isDivisible, state);
            }

            var asset = contracts[transferRecord.asset];
            if (asset.isDivisible)
            {
                SaveDivisibleNFTBalance(transferRecord, snapshot);
            }
            else
            {
                SaveNFTBalance(transferRecord);
            }
        }
    }

    private void SaveDivisibleNFTBalance(TransferRecord record, DataCache snapshot)
    {
        if (record.tokenId == null)
        {
            TokensTracker.PluginLogger?.Warning("Fault: from[{From}] to[{To}] get {Asset} token is null", record.from, record.to, record.asset);
            return;
        }

        // Mint and burn notifications use a null endpoint, represented by UInt160.Zero.
        var first = record.from == UInt160.Zero ? record.to : record.from;
        if (first == UInt160.Zero) return;
        var second = record.to != UInt160.Zero && record.to != first ? record.to : null;

        using ScriptBuilder sb = new();
        sb.EmitDynamicCall(record.asset, "balanceOf", CallFlags.ReadOnly, first, record.tokenId);
        if (second is not null)
            sb.EmitDynamicCall(record.asset, "balanceOf", CallFlags.ReadOnly, second, record.tokenId);
        using ApplicationEngine engine = ApplicationEngine.Run(sb.ToArray(), snapshot, settings: _neoSystem.Settings, gas: 3400_0000);
        if (engine.State.HasFlag(VMState.FAULT) || engine.ResultStack.Count != (second is null ? 1 : 2))
        {
            TokensTracker.PluginLogger?.Warning("Fault: from[{From}] to[{To}] get {Asset} token [{TokenId}] balance fault",
                record.from, record.to, record.asset, record.tokenId.ToHexString());
            return;
        }
        var secondBalance = second is null ? null : engine.ResultStack.Pop();
        var firstBalance = engine.ResultStack.Pop();
        if (firstBalance is not Integer || secondBalance is not (null or Integer))
        {
            TokensTracker.PluginLogger?.Warning("Fault: from[{From}] to[{To}] get {Asset} token [{TokenId}] balance not number",
                record.from, record.to, record.asset, record.tokenId.ToHexString());
            return;
        }

        SaveBalance(new Nep11BalanceKey(first, record.asset, record.tokenId), firstBalance.GetInteger());
        if (second is not null)
            SaveBalance(new Nep11BalanceKey(second, record.asset, record.tokenId), secondBalance!.GetInteger());
    }

    private void SaveBalance(Nep11BalanceKey key, BigInteger balance)
    {
        if (balance.IsZero)
        {
            Delete(Nep11BalancePrefix, key);
            return;
        }

        Put(Nep11BalancePrefix, key, new TokenBalance { Balance = balance, LastUpdatedBlock = _currentHeight });
    }

    private void SaveNFTBalance(TransferRecord record)
    {
        if (record.tokenId == null)
        {
            TokensTracker.PluginLogger?.Warning("Fault: from[{From}] to[{To}] get {Asset} token is null", record.from, record.to, record.asset);
            return;
        }

        if (record.from != UInt160.Zero)
        {
            Delete(Nep11BalancePrefix, new Nep11BalanceKey(record.from, record.asset, record.tokenId));
        }

        if (record.to != UInt160.Zero)
        {
            Put(Nep11BalancePrefix,
                new Nep11BalanceKey(record.to, record.asset, record.tokenId),
                new TokenBalance { Balance = 1, LastUpdatedBlock = _currentHeight });
        }
    }


    private void HandleNotificationNep11(IVerifiable? scriptContainer, UInt160 asset, Array stateItems, List<TransferRecord> transfers, ref uint transferIndex)
    {
        if (stateItems.Count != 4) return;
        var transferRecord = GetTransferRecord(asset, stateItems);
        if (transferRecord == null || transferRecord.tokenId == null) return;

        transfers.Add(transferRecord);
        if (scriptContainer is Transaction transaction)
        {
            RecordTransferHistoryNep11(asset, transferRecord.from, transferRecord.to, transferRecord.tokenId, transferRecord.amount, transaction.Hash, ref transferIndex);
        }
    }

    private void RecordTransferHistoryNep11(UInt160 contractHash, UInt160 from, UInt160 to, ByteString tokenId, BigInteger amount, UInt256 txHash, ref uint transferIndex)
    {
        if (_currentBlock is null) return; // _currentBlock already set in OnPersist
        if (!_shouldTrackHistory) return;
        if (from != UInt160.Zero)
        {
            Put(Nep11TransferSentPrefix,
                new Nep11TransferKey(from, _currentBlock.Header.Timestamp, contractHash, tokenId, transferIndex),
                new TokenTransfer
                {
                    Amount = amount,
                    UserScriptHash = to,
                    BlockIndex = _currentHeight,
                    TxHash = txHash
                });
        }

        if (to != UInt160.Zero)
        {
            Put(Nep11TransferReceivedPrefix,
                new Nep11TransferKey(to, _currentBlock.Header.Timestamp, contractHash, tokenId, transferIndex),
                new TokenTransfer
                {
                    Amount = amount,
                    UserScriptHash = from,
                    BlockIndex = _currentHeight,
                    TxHash = txHash
                });
        }
        transferIndex++;
    }


    [RpcMethod]
    public JToken GetNep11Transfers(Address address, ulong startTime = 0, ulong endTime = 0)
    {
        _shouldTrackHistory.True_Or(RpcError.MethodNotFound);

        var userScriptHash = address.ScriptHash;

        // If start time not present, default to 1 week of history.
        startTime = startTime == 0 ? (DateTime.UtcNow - TimeSpan.FromDays(7)).ToTimestampMS() : startTime;
        endTime = endTime == 0 ? DateTime.UtcNow.ToTimestampMS() : endTime;
        (endTime >= startTime).True_Or(RpcError.InvalidParams);

        JObject json = new();
        json["address"] = userScriptHash.ToAddress(_neoSystem.Settings.AddressVersion);
        JArray transfersSent = new();
        json["sent"] = transfersSent;
        JArray transfersReceived = new();
        json["received"] = transfersReceived;
        AddNep11Transfers(Nep11TransferSentPrefix, userScriptHash, startTime, endTime, transfersSent);
        AddNep11Transfers(Nep11TransferReceivedPrefix, userScriptHash, startTime, endTime, transfersReceived);
        return json;
    }

    [RpcMethod]
    public JToken GetNep11Balances(Address address)
    {
        var userScriptHash = address.ScriptHash;

        JObject json = new();
        JArray balances = new();
        json["address"] = userScriptHash.ToAddress(_neoSystem.Settings.AddressVersion);
        json["balance"] = balances;

        var map = new Dictionary<UInt160, List<(string tokenid, BigInteger amount, uint height)>>();
        int count = 0;
        byte[] prefix = Key(Nep11BalancePrefix, userScriptHash);
        foreach (var (key, value) in _db.FindPrefix<Nep11BalanceKey, TokenBalance>(prefix))
        {
            // Earlier versions stored a zero balance after the last unit of a divisible token was transferred.
            if (value.Balance.IsZero)
                continue;
            if (NativeContract.ContractManagement.GetContract(_neoSystem.StoreView, key.AssetScriptHash) is null)
                continue;
            if (!map.TryGetValue(key.AssetScriptHash, out var list))
            {
                map[key.AssetScriptHash] = list = new List<(string, BigInteger, uint)>();
            }
            list.Add((key.Token.GetSpan().ToHexString(), value.Balance, value.LastUpdatedBlock));
            count++;
            if (count >= _maxResults)
            {
                break;
            }
        }
        foreach (var key in map.Keys)
        {
            try
            {
                using var script = new ScriptBuilder();
                script.EmitDynamicCall(key, "decimals");
                script.EmitDynamicCall(key, "symbol");

                var engine = ApplicationEngine.Run(script.ToArray(), _neoSystem.StoreView, settings: _neoSystem.Settings);
                var symbol = engine.ResultStack.Pop().GetString();
                var decimals = engine.ResultStack.Pop().GetInteger();
                var name = NativeContract.ContractManagement.GetContract(_neoSystem.StoreView, key)!.Manifest.Name;

                balances.Add(new JObject
                {
                    ["assethash"] = key.ToString(),
                    ["name"] = name,
                    ["symbol"] = symbol,
                    ["decimals"] = decimals.ToString(),
                    ["tokens"] = new JArray(map[key].Select(v => new JObject
                    {
                        ["tokenid"] = v.tokenid,
                        ["amount"] = v.amount.ToString(),
                        ["lastupdatedblock"] = v.height
                    })),
                });
            }
            catch { }
        }
        return json;
    }

    [RpcMethod]
    public JToken GetNep11Properties(Address address, string tokenId)
    {
        var nep11Hash = address.ScriptHash;

        var token = Result.Ok_Or(() => tokenId.HexToBytes(), RpcError.InvalidParams.WithData("Invalid token ID"));
        using ScriptBuilder sb = new();
        sb.EmitDynamicCall(nep11Hash, "properties", CallFlags.ReadOnly, token);
        using var snapshot = _neoSystem.GetSnapshotCache();

        using var engine = ApplicationEngine.Run(sb.ToArray(), snapshot, settings: _neoSystem.Settings);
        JObject json = new();

        if (engine.State == VMState.HALT)
        {
            var map = engine.ResultStack.Pop<Map>();
            foreach (var keyValue in map)
            {
                if (keyValue.Value is CompoundType) continue;
                var key = keyValue.Key.GetString()
                    ?? throw new RpcException(RpcError.InternalServerError.WithData("unexpected null key"));
                if (_properties.Contains(key))
                {
                    json[key] = keyValue.Value.GetString();
                }
                else
                {
                    json[key] = keyValue.Value.IsNull ? null : keyValue.Value.GetSpan().ToBase64();
                }
            }
        }
        else
        {
            throw new RpcException(RpcError.ExecutionFailed);
        }
        return json;
    }

    private void AddNep11Transfers(byte dbPrefix, UInt160 userScriptHash, ulong startTime, ulong endTime, JArray parentJArray)
    {
        foreach (var (key, value) in QueryTransfersDescending<Nep11TransferKey, TokenTransfer>(dbPrefix, userScriptHash, startTime, endTime, _maxResults))
        {
            JObject transfer = ToJson(key, value);
            transfer["tokenid"] = key.Token.GetSpan().ToHexString();
            parentJArray.Add(transfer);
        }
    }
}
