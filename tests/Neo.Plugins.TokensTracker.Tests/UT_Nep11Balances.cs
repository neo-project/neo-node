// Copyright (C) 2015-2026 The Neo Project.
//
// UT_Nep11Balances.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.IO;
using Neo.Json;
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.RpcServer.Model;
using Neo.Plugins.Trackers;
using Neo.Plugins.Trackers.NEP_11;
using Neo.SmartContract;
using Neo.SmartContract.Manifest;
using Neo.SmartContract.Native;
using Neo.VM;
using System.Numerics;
using System.Reflection;

namespace Neo.Plugins.TokensTracker.Tests;

[TestClass]
public class UT_Nep11Balances
{
    private const byte BalancePrefix = 0xf8;
    private static readonly UInt160 Asset = Address(3);
    private static readonly UInt160 Alice = Address(1);
    private static readonly UInt160 Bob = Address(2);
    private static readonly byte[] TokenA = [0x31];
    private static readonly byte[] TokenB = [0x32];

    [TestMethod]
    public void DivisibleTokenIsNoLongerTrackedAfterItsLastUnitIsTransferred()
    {
        using var system = CreateSystem(out var contract);
        using var database = new MemoryStore();
        using var tracker = new Nep11Tracker(database, 1, true, system);

        SetBalances(system, contract, (Alice, TokenA, 1), (Bob, TokenA, 1), (Alice, TokenB, 5), (Bob, TokenB, 1));
        PersistTransfers(system, tracker, contract, 1, (Bob, Alice, TokenA, 1), (Bob, Alice, TokenB, 5));
        CollectionAssert.AreEqual(new[] { "31=1" }, QueryBalances(system, tracker, Alice));

        SetBalances(system, contract, (Alice, TokenA, 0), (Bob, TokenA, 2));
        PersistTransfers(system, tracker, contract, 2, (Alice, Bob, TokenA, 1));

        CollectionAssert.AreEqual(new[] { "32=5" }, QueryBalances(system, tracker, Alice));
        CollectionAssert.AreEqual(new[] { "31=2" }, QueryBalances(system, tracker, Bob));
        Assert.IsFalse(database.Contains(BalanceKey(Alice, TokenA)));

        // The token is tracked again when the account gets it back.
        SetBalances(system, contract, (Alice, TokenA, 2), (Bob, TokenA, 0));
        PersistTransfers(system, tracker, contract, 3, (Bob, Alice, TokenA, 2));
        CollectionAssert.AreEqual(new[] { "31=2" }, QueryBalances(system, tracker, Alice));
        CollectionAssert.AreEqual(new[] { "32=1" }, QueryBalances(system, tracker, Bob));
    }

    [TestMethod]
    public void MintAndBurnOnlyQueryTheTokenHolder()
    {
        using var system = CreateSystem(out var contract);
        using var database = new MemoryStore();
        using var tracker = new Nep11Tracker(database, 1, true, system);

        SetBalances(system, contract, (Alice, TokenA, 5));
        PersistTransfers(system, tracker, contract, 1, (null, Alice, TokenA, 5));
        CollectionAssert.AreEqual(new[] { "31=5" }, QueryBalances(system, tracker, Alice));

        SetBalances(system, contract, (Alice, TokenA, 0));
        PersistTransfers(system, tracker, contract, 2, (Alice, null, TokenA, 5));
        Assert.IsFalse(database.Contains(BalanceKey(Alice, TokenA)));
        Assert.IsFalse(database.Contains(BalanceKey(UInt160.Zero, TokenA)));
    }

    [TestMethod]
    public void SelfTransferRetainsTheCurrentBalance()
    {
        using var system = CreateSystem(out var contract);
        using var database = new MemoryStore();
        using var tracker = new Nep11Tracker(database, 1, true, system);

        SetBalances(system, contract, (Alice, TokenA, 5));
        PersistTransfers(system, tracker, contract, 1, (Alice, Alice, TokenA, 1));
        CollectionAssert.AreEqual(new[] { "31=5" }, QueryBalances(system, tracker, Alice));
    }

    [TestMethod]
    public void ZeroBalancesStoredByEarlierVersionsAreNotReturned()
    {
        using var system = CreateSystem(out _);
        using var database = new MemoryStore();
        using var tracker = new Nep11Tracker(database, 1, true, system);
        database.Put(BalanceKey(Alice, TokenA), new TokenBalance { Balance = 0, LastUpdatedBlock = 2 }.ToArray());
        Assert.HasCount(0, (JArray)tracker.GetNep11Balances(new Address(Alice, system.Settings.AddressVersion))["balance"]!);

        database.Put(BalanceKey(Alice, TokenB), new TokenBalance { Balance = 5, LastUpdatedBlock = 1 }.ToArray());
        CollectionAssert.AreEqual(new[] { "32=5" }, QueryBalances(system, tracker, Alice));
    }

    private static string[] QueryBalances(NeoSystem system, Nep11Tracker tracker, UInt160 account)
    {
        var balances = (JArray)tracker.GetNep11Balances(new Address(account, system.Settings.AddressVersion))["balance"]!;
        return balances.SelectMany(b => (JArray)b!["tokens"]!)
            .Select(t => $"{t!["tokenid"]!.AsString()}={t["amount"]!.AsString()}").ToArray();
    }

    private static byte[] BalanceKey(UInt160 account, byte[] token) =>
        [BalancePrefix, .. new Nep11BalanceKey(account, Asset, token).ToArray()];

    private static void SetBalances(NeoSystem system, ContractState contract, params (UInt160 account, byte[] token, int amount)[] balances)
    {
        using var snapshot = system.GetSnapshotCache();
        foreach (var (account, token, amount) in balances)
        {
            byte[] key = [.. account.ToArray(), .. token];
            snapshot.GetAndChange(new StorageKey { Id = contract.Id, Key = key }, () => new StorageItem())!.Value = new BigInteger(amount).ToByteArray();
        }
        snapshot.Commit();
    }

    private static void PersistTransfers(NeoSystem system, Nep11Tracker tracker, ContractState contract, uint height,
        params (UInt160? from, UInt160? to, byte[] token, int amount)[] transfers)
    {
        using var script = new ScriptBuilder();
        foreach (var (from, to, token, amount) in transfers)
        {
            script.EmitPush(token);
            script.EmitPush(amount);
            if (to is null) script.Emit(OpCode.PUSHNULL);
            else script.EmitPush(to.ToArray());
            if (from is null) script.Emit(OpCode.PUSHNULL);
            else script.EmitPush(from.ToArray());
            script.EmitPush(4);
            script.Emit(OpCode.PACK);
            script.EmitPush("Transfer");
            script.EmitSysCall(ApplicationEngine.System_Runtime_Notify);
        }
        var tx = new Transaction { Script = new byte[] { (byte)OpCode.RET }, Signers = [], Attributes = [], Witnesses = [] };
        using var snapshot = system.GetSnapshotCache();
        using var engine = ApplicationEngine.Create(TriggerType.Application, tx, snapshot, system.GenesisBlock, settings: system.Settings, gas: 10_00000000);
        engine.LoadScript(script.ToArray(), configureState: state =>
        {
            state.Contract = contract;
            state.ScriptHash = Asset;
        });
        Assert.AreEqual(VMState.HALT, engine.Execute(), engine.FaultException?.ToString());
        // Core exposes execution events to plugins, but its event constructor is internal.
        var execution = (Blockchain.ApplicationExecuted)Activator.CreateInstance(typeof(Blockchain.ApplicationExecuted),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [engine], null)!;
        var block = new Block
        {
            Header = new Header
            {
                Index = height,
                Timestamp = height,
                PrevHash = UInt256.Zero,
                MerkleRoot = UInt256.Zero,
                NextConsensus = UInt160.Zero,
                Witness = new Witness { InvocationScript = ReadOnlyMemory<byte>.Empty, VerificationScript = ReadOnlyMemory<byte>.Empty }
            },
            Transactions = [tx]
        };
        tracker.ResetBatch();
        tracker.OnPersist(system, block, snapshot, [execution]);
        tracker.Commit();
    }

    private static NeoSystem CreateSystem(out ContractState contract)
    {
        var settings = ProtocolSettings.Default with
        {
            StandbyCommittee = System.Collections.Immutable.ImmutableArray.Create(Neo.Cryptography.ECC.ECCurve.Secp256r1.G),
            ValidatorsCount = 1
        };
        var system = new NeoSystem(settings, new MemoryProvider());

        using var script = new ScriptBuilder();
        script.EmitPush(2);
        script.Emit(OpCode.RET);
        var symbol = script.Length;
        script.EmitPush("TEST");
        script.Emit(OpCode.RET);
        // balanceOf(account, tokenId) returns the integer stored under account + tokenId.
        var balanceOf = script.Length;
        script.Emit(OpCode.INITSLOT, new byte[] { 0, 2 });
        script.Emit(OpCode.LDARG0);
        script.Emit(OpCode.LDARG1);
        script.Emit(OpCode.CAT);
        script.EmitSysCall(ApplicationEngine.System_Storage_GetReadOnlyContext);
        script.EmitSysCall(ApplicationEngine.System_Storage_Get);
        script.Emit(OpCode.CONVERT, new byte[] { (byte)Neo.VM.Types.StackItemType.Integer });
        script.Emit(OpCode.RET);

        contract = new ContractState
        {
            Id = 123,
            Hash = Asset,
            Nef = new NefFile { Compiler = "test", Source = "", Tokens = [], Script = script.ToArray() },
            Manifest = new ContractManifest
            {
                Name = "DivisibleNFT",
                Groups = [],
                SupportedStandards = ["NEP-11"],
                Permissions = [ContractPermission.DefaultPermission],
                Trusts = WildcardContainer<ContractPermissionDescriptor>.Create(),
                Abi = new ContractAbi
                {
                    Methods =
                    [
                        Method("decimals", 0, ContractParameterType.Integer),
                        Method("symbol", symbol, ContractParameterType.String),
                        Method("balanceOf", balanceOf, ContractParameterType.Integer, ContractParameterType.Hash160, ContractParameterType.ByteArray)
                    ],
                    Events = [new ContractEventDescriptor
                    {
                        Name = "Transfer",
                        Parameters = Parameters(ContractParameterType.Hash160, ContractParameterType.Hash160,
                            ContractParameterType.Integer, ContractParameterType.ByteArray)
                    }]
                }
            }
        };
        contract.Nef.CheckSum = NefFile.ComputeChecksum(contract.Nef);
        using var snapshot = system.GetSnapshotCache();
        snapshot.Add(new KeyBuilder(NativeContract.ContractManagement.Id, 8).Add(Asset), new StorageItem(contract));
        snapshot.Commit();
        return system;
    }

    private static ContractMethodDescriptor Method(string name, int offset, ContractParameterType returnType, params ContractParameterType[] parameters) =>
        new() { Name = name, Offset = offset, Safe = true, ReturnType = returnType, Parameters = Parameters(parameters) };

    private static ContractParameterDefinition[] Parameters(params ContractParameterType[] types) =>
        types.Select((type, i) => new ContractParameterDefinition { Name = "arg" + i, Type = type }).ToArray();

    private static UInt160 Address(byte value) => new(Enumerable.Repeat(value, UInt160.Length).ToArray());

    private sealed class MemoryProvider : IStoreProvider
    {
        public string Name => "Nep11BalancesTest";
        public IStore GetStore(string? path) => new MemoryStore();
    }
}
