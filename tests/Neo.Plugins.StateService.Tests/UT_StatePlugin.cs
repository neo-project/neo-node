// Copyright (C) 2015-2026 The Neo Project.
//
// UT_StatePlugin.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Microsoft.Extensions.Configuration;
using Neo.Cryptography.MPTTrie;
using Neo.Extensions;
using Neo.Json;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.RpcServer;
using Neo.Plugins.StateService.Network;
using Neo.Plugins.StateService.Storage;
using Neo.SmartContract;
using Neo.SmartContract.Manifest;
using Neo.SmartContract.Native;
using Neo.VM;
using System.Reflection;

namespace Neo.Plugins.StateService.Tests;

[TestClass]
public class UT_StatePlugin
{
    private const uint TestNetwork = 5195086u;
    private const string RootHashHex = "0x1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef";
    private const string ScriptHashHex = "0x1234567890abcdef1234567890abcdef12345678";

    private static readonly ProtocolSettings s_protocol = TestProtocolSettings.Default with { Network = TestNetwork };

    private StatePlugin? _statePlugin;
    private TestBlockchain.TestNeoSystem? _system;

    [TestInitialize]
    public void Setup()
    {
        _statePlugin = new StatePlugin();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PluginConfiguration:FullState"] = "true",
            })
            .Build()
            .GetSection("PluginConfiguration");
        StateServiceSettings.Load(config);
        Assert.IsTrue(StateServiceSettings.Default.FullState);

        // StatePlugin.OnSystemLoaded it's called during the NeoSystem constructor
        _system = new TestBlockchain.TestNeoSystem(s_protocol);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _statePlugin?.Dispose();
        _system?.Dispose();
    }

    [TestMethod]
    public void TestGetStateHeight_Basic()
    {
        var result = _statePlugin!.GetStateHeight();

        Assert.IsNotNull(result);
        Assert.IsInstanceOfType<JObject>(result);

        Assert.AreEqual("{\"localrootindex\":0,\"validatedrootindex\":null}", result.ToString());
    }

    [TestMethod]
    public void TestGetStateRoot_WithInvalidIndex_ShouldThrowRpcException()
    {
        var exception = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.GetStateRoot(999));
        Assert.AreEqual(RpcError.UnknownStateRoot.Code, exception.HResult);
    }

    [TestMethod]
    public void TestGetProof_WithInvalidKey_ShouldThrowRpcException()
    {
        var rootHash = UInt256.Parse(RootHashHex);
        var scriptHash = UInt160.Parse(ScriptHashHex);
        var invalidKey = "invalid_base64_string";

        var exception = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.GetProof(rootHash, scriptHash, invalidKey));
        Assert.AreEqual(RpcError.InvalidParams.Code, exception.HResult);
    }

    [TestMethod]
    public void TestVerifyProof_WithInvalidProof_ShouldThrowRpcException()
    {
        var rootHash = UInt256.Parse(RootHashHex);
        var invalidProof = "invalid_proof_string";

        var exception = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.VerifyProof(rootHash, invalidProof));
        Assert.AreEqual(RpcError.InvalidParams.Code, exception.HResult);
    }

    [TestMethod]
    [DataRow("AA==")]
    [DataRow("AP0AAQ==")]
    public void TestVerifyProof_WithMalformedProof_UsesInvalidParams(string proof)
    {
        var exception = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.VerifyProof(UInt256.Zero, proof));
        Assert.AreEqual(RpcError.InvalidParams.Code, exception.HResult);
    }

    [TestMethod]
    public void TestUnknownRoot_UsesUnknownContract()
    {
        var scriptHash = UInt160.Parse(ScriptHashHex);
        var getState = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.GetState(UInt256.Zero, scriptHash, [0x01]));
        var getProof = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.GetProof(UInt256.Zero, scriptHash, "AQ=="));
        Assert.AreEqual(RpcError.UnknownContract.Code, getState.HResult);
        Assert.AreEqual(RpcError.UnknownContract.Code, getProof.HResult);
    }

    [TestMethod]
    public void TestMissingStorageKey_UsesInvalidParams()
    {
        var scriptHash = UInt160.Parse(ScriptHashHex);
        var rootHash = SetupMockContractAndStorage(scriptHash);
        var exception = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.GetState(rootHash, scriptHash, [0xff]));
        Assert.AreEqual(RpcError.InvalidParams.Code, exception.HResult);
    }

    [TestMethod]
    public void TestFindStates_StartKeyOutsidePrefix_UsesInvalidParams()
    {
        var scriptHash = UInt160.Parse(ScriptHashHex);
        var rootHash = SetupMockContractAndStorage(scriptHash);
        var exception = Assert.ThrowsExactly<RpcException>(() => _statePlugin!.FindStates(rootHash, scriptHash, [0x01], [0x02]));
        Assert.AreEqual(RpcError.InvalidParams.Code, exception.HResult);
    }

    [TestMethod]
    public void TestGetStateRoot_WithMockData_ShouldReturnStateRoot()
    {
        SetupMockStateRoot(1, UInt256.Parse(RootHashHex));
        var result = _statePlugin!.GetStateRoot(1);

        Assert.IsNotNull(result);
        Assert.IsInstanceOfType<JObject>(result);

        var json = (JObject)result;
        Assert.AreEqual(0x00, json["version"]?.AsNumber());
        Assert.AreEqual(1u, json["index"]?.AsNumber());
        Assert.IsNotNull(json["roothash"]);
        Assert.IsNotNull(json["witnesses"]);
    }

    [TestMethod]
    public void TestGetProof_WithMockData_ShouldReturnProof()
    {
        Assert.IsTrue(StateServiceSettings.Default.FullState);

        var scriptHash = UInt160.Parse(ScriptHashHex);
        var rootHash = SetupMockContractAndStorage(scriptHash);
        SetupMockStateRoot(1, rootHash);

        var result = _statePlugin!.GetProof(rootHash, scriptHash, Convert.ToBase64String([0x01, 0x02]));

        Assert.IsNotNull(result);
        Assert.IsInstanceOfType<JString>(result);

        var proof = ((JString)result).Value; // long string
        Assert.IsFalse(string.IsNullOrEmpty(proof));
    }

    [TestMethod]
    public void TestGetState_WithMockData_ShouldReturnValue()
    {
        var scriptHash = UInt160.Parse(ScriptHashHex);

        var rootHash = SetupMockContractAndStorage(scriptHash);
        SetupMockStateRoot(1, rootHash);

        var result = _statePlugin!.GetState(rootHash, scriptHash, [0x01, 0x02]);
        Assert.IsNotNull(result);
        Assert.IsInstanceOfType<JString>(result);
        Assert.AreEqual("aabb", Convert.FromBase64String(result.AsString() ?? "").ToHexString());
    }

    [TestMethod]
    public void TestFindStates_WithMockData_ShouldReturnResults()
    {
        var scriptHash = UInt160.Parse(ScriptHashHex);
        var rootHash = SetupMockContractAndStorage(scriptHash);
        SetupMockStateRoot(1, rootHash);

        var result = _statePlugin!.FindStates(rootHash, scriptHash, []);
        Assert.IsNotNull(result);
        Assert.IsInstanceOfType<JObject>(result);

        var jsonResult = (JObject)result;
        Assert.IsNotNull(jsonResult["results"]);
        Assert.IsInstanceOfType<JArray>(jsonResult["results"]);

        var results = (JArray)jsonResult["results"]!;
        Assert.HasCount(2, results);

        Assert.AreEqual("0102", Convert.FromBase64String(results[0]?["key"]?.AsString() ?? "").ToHexString());
        Assert.AreEqual("0304", Convert.FromBase64String(results[1]?["key"]?.AsString() ?? "").ToHexString());
        Assert.AreEqual("aabb", Convert.FromBase64String(results[0]?["value"]?.AsString() ?? "").ToHexString());
        Assert.AreEqual("ccdd", Convert.FromBase64String(results[1]?["value"]?.AsString() ?? "").ToHexString());
        Assert.IsFalse(jsonResult["truncated"]?.AsBoolean());
    }

    [TestMethod]
    public void TestDuplicateFutureStateRoot_ShouldBeIgnored()
    {
        var futureRoot = new StateRoot
        {
            Version = StateRoot.CurrentVersion,
            Index = 2,
            RootHash = UInt256.Parse(RootHashHex),
            Witness = Witness.Empty
        };

        Assert.IsTrue(AddStateRoot(futureRoot));
        Assert.IsFalse(AddStateRoot(futureRoot));
    }

    [TestMethod]
    public void LargeContractStateCanBePersistedAndReloaded()
    {
        var script = Enumerable.Repeat((byte)OpCode.NOP, 50_000).ToArray();
        script[^1] = (byte)OpCode.RET;
        var nef = new NefFile { Compiler = "test", Source = "", Tokens = [], Script = script };
        nef.CheckSum = NefFile.ComputeChecksum(nef);
        var hash = UInt160.Parse(ScriptHashHex);
        var manifest = new ContractManifest
        {
            Name = "LargeContract",
            Groups = [],
            SupportedStandards = [],
            Abi = new ContractAbi
            {
                Methods = [new ContractMethodDescriptor { Name = "main", Offset = 0, Parameters = [],
                    ReturnType = ContractParameterType.Void, Safe = true }],
                Events = []
            },
            Permissions = [],
            Trusts = WildcardContainer<ContractPermissionDescriptor>.CreateWildcard(),
            Extra = new JObject { ["padding"] = new string('A', 20_000) }
        };
        Assert.IsTrue(manifest.IsValid(ExecutionEngineLimits.Default, hash));
        var contract = new ContractState
        {
            Id = 123,
            Hash = hash,
            Nef = NefFile.Parse(nef.ToArray()),
            Manifest = ContractManifest.Parse(manifest.ToJson().ToByteArray(false))
        };
        Neo.SmartContract.Helper.Check(new Script(contract.Nef.Script, true), contract.Manifest.Abi);
        var item = StorageItem.CreateSealed(contract);
        var bytes = item.ToArray();
        Assert.IsTrue(bytes.Length > 65_539);
        Assert.IsTrue(bytes.Length <= ExecutionEngineLimits.Default.MaxItemSize);
        var key = new KeyBuilder(NativeContract.ContractManagement.Id, 8).Add(hash);
        using var changes = _system!.GetSnapshotCache();
        changes.Add(key, item);
        StateStore.Singleton.UpdateLocalStateRootSnapshot(1, changes.GetChangeSet().ToArray());
        StateStore.Singleton.UpdateLocalStateRoot(1);
        using var reloaded = StateStore.Singleton.GetSnapshot();
        Assert.AreEqual(1u, reloaded.CurrentLocalRootIndex());
        CollectionAssert.AreEqual(bytes, reloaded.Trie[key.ToArray()]);
    }

    [TestMethod]
    public void TemporaryStorageRecordsWithMaxSizedUserKeysCanBePersisted()
    {
        // Mirrors TemporaryStorage.MakeRecordStorageKey / MakeValidTillStorageKey:
        // Record    = id(4) + prefix(1) + contractId(4) + userKey(64)                = 73 bytes
        // ValidTill = id(4) + prefix(1) + validTill(8) + contractId(4) + userKey(64) = 81 bytes
        var id = NativeContract.TemporaryStorage.Id;
        var userKey = new byte[ApplicationEngine.MaxStorageKeySize];
        StorageKey recordKey = new KeyBuilder(id, 0x01, sizeof(int) + ApplicationEngine.MaxStorageKeySize)
            .AddLittleEndian(123).Add(userKey);
        StorageKey validTillKey = new KeyBuilder(id, 0x02, sizeof(ulong) + sizeof(int) + ApplicationEngine.MaxStorageKeySize)
            .AddBigEndian(1_900_000_000ul).Add(recordKey.Key.Span[1..]);
        Assert.AreEqual(73, recordKey.ToArray().Length);
        Assert.AreEqual(81, validTillKey.ToArray().Length);
        // Differs from recordKey only in the last user key byte, so the trie stores both under
        // an extension node whose key is longer than the regular storage key limit.
        var recordKey2 = new KeyBuilder(id, 0x01, sizeof(int) + ApplicationEngine.MaxStorageKeySize)
            .AddLittleEndian(123).Add(userKey[..^1]).Add((byte)0x01);

        using var changes = _system!.GetSnapshotCache();
        changes.Add(recordKey, new StorageItem(new byte[] { 0xaa }));
        changes.Add(recordKey2, new StorageItem(new byte[] { 0xcc }));
        changes.Add(validTillKey, new StorageItem(new byte[] { 0xbb }));
        StateStore.Singleton.UpdateLocalStateRootSnapshot(1, changes.GetChangeSet().ToArray());
        StateStore.Singleton.UpdateLocalStateRoot(1);
        using var reloaded = StateStore.Singleton.GetSnapshot();
        CollectionAssert.AreEqual(new byte[] { 0xaa }, reloaded.Trie[recordKey.ToArray()]);
        CollectionAssert.AreEqual(new byte[] { 0xcc }, reloaded.Trie[recordKey2.ToArray()]);
        CollectionAssert.AreEqual(new byte[] { 0xbb }, reloaded.Trie[validTillKey.ToArray()]);
    }

    [TestMethod]
    public void FailedSnapshotPreparationDoesNotCommitPartialTrieChanges()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["PluginConfiguration:FullState"] = "false" }).Build().GetSection("PluginConfiguration");
        StateServiceSettings.Load(config);
        var key = new StorageKey { Id = 123, Key = new byte[] { 1 } };
        using var changes = _system!.GetSnapshotCache();
        changes.Add(key, new StorageItem(new byte[] { 0xaa }));
        StateStore.Singleton.UpdateLocalStateRootSnapshot(1, changes.GetChangeSet().ToArray());
        changes.Commit();
        StateStore.Singleton.UpdateLocalStateRoot(1);
        var previousRoot = StateStore.Singleton.CurrentLocalRootHash;

        using var failingChanges = _system.GetSnapshotCache();
        failingChanges.GetAndChange(key)!.Value = new byte[] { 0xbb };
        // Fail after modifying a live trie path, independently of the leaf size limit.
        IEnumerable<KeyValuePair<StorageKey, DataCache.Trackable>> FailAfterFirstChange()
        {
            foreach (var change in failingChanges.GetChangeSet()) yield return change;
            throw new InvalidOperationException("Injected preparation failure");
        }
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            StateStore.Singleton.UpdateLocalStateRootSnapshot(2, FailAfterFirstChange()));
        StateStore.Singleton.UpdateLocalStateRoot(2);
        Assert.AreEqual(1u, StateStore.Singleton.LocalRootIndex);
        Assert.AreEqual(previousRoot, StateStore.Singleton.CurrentLocalRootHash);
        using (var reloaded = StateStore.Singleton.GetSnapshot())
            CollectionAssert.AreEqual(new StorageItem(new byte[] { 0xaa }).ToArray(), reloaded.Trie[key.ToArray()]);

        // Retrying the complete change set must still resolve the original trie nodes.
        StateStore.Singleton.UpdateLocalStateRootSnapshot(2, failingChanges.GetChangeSet().ToArray());
        StateStore.Singleton.UpdateLocalStateRoot(2);
        using var recovered = StateStore.Singleton.GetSnapshot();
        Assert.AreEqual(2u, recovered.CurrentLocalRootIndex());
        CollectionAssert.AreEqual(new StorageItem(new byte[] { 0xbb }).ToArray(), recovered.Trie[key.ToArray()]);
    }

    private static void SetupMockStateRoot(uint index, UInt256 rootHash)
    {
        var stateRoot = new StateRoot { Index = index, RootHash = rootHash, Witness = Witness.Empty };
        using var store = StateStore.Singleton.GetSnapshot();
        store.AddLocalStateRoot(stateRoot);
        store.Commit();
    }

    private static bool AddStateRoot(StateRoot stateRoot)
    {
        var method = typeof(StateStore).GetMethod("OnNewStateRoot", BindingFlags.Instance | BindingFlags.NonPublic);
        return (bool)method!.Invoke(StateStore.Singleton, [stateRoot])!;
    }

    private static UInt256 SetupMockContractAndStorage(UInt160 scriptHash)
    {
        var nef = new NefFile { Compiler = "mock", Source = "mock", Tokens = [], Script = new byte[] { 0x01 } };
        nef.CheckSum = NefFile.ComputeChecksum(nef);

        var contractState = new ContractState
        {
            Id = 1,
            Hash = scriptHash,
            Nef = nef,
            Manifest = new ContractManifest()
            {
                Name = "TestContract",
                Groups = [],
                SupportedStandards = [],
                Abi = new ContractAbi() { Methods = [], Events = [] },
                Permissions = [],
                Trusts = WildcardContainer<ContractPermissionDescriptor>.CreateWildcard(),
            }
        };

        var contractKey = new StorageKey
        {
            Id = NativeContract.ContractManagement.Id,
            Key = new byte[] { 8 }.Concat(scriptHash.ToArray()).ToArray(),
        };

        var contractValue = BinarySerializer.Serialize(contractState.ToStackItem(), ExecutionEngineLimits.Default);

        using var storeSnapshot = StateStore.Singleton.GetStoreSnapshot();
        var trie = new Trie(storeSnapshot, null);
        trie.Put(contractKey.ToArray(), contractValue);

        var key1 = new StorageKey { Id = 1, Key = new byte[] { 0x01, 0x02 } };
        var value1 = new StorageItem { Value = new byte[] { 0xaa, 0xbb } };
        trie.Put(key1.ToArray(), value1.ToArray());

        var key2 = new StorageKey { Id = 1, Key = new byte[] { 0x03, 0x04 } };
        var value2 = new StorageItem { Value = new byte[] { 0xcc, 0xdd } };
        trie.Put(key2.ToArray(), value2.ToArray());

        trie.Commit();
        storeSnapshot.Commit();

        return trie.Root.Hash;
    }
}
