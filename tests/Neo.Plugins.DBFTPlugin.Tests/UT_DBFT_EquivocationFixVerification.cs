// Copyright (C) 2015-2026 The Neo Project.
//
// UT_DBFT_EquivocationFixVerification.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable
// Offline equivocation recovery and negative regression tests:
// 1. 7-node single-Byzantine-primary PrepareRequest equivocation (full honest gossip + IgnoreRecoveryLogs=false)
//    cleanly recovers via quorum-backed RecoveryMessage, commits prB, advances to Height >= 3 with zero fork,
//    and emits ZERO duplicate PrepareResponse per validator in (Height, View).
// 2. Non-empty transaction equivocation where prB contains a real signed transaction missing from minority mempools
//    resets stale MerkleRoot, fetches & validates the transaction via OnTransaction, emits ZERO duplicate PrepareResponse,
//    and finalizes Block 1 with the transaction cleanly across all 6 honest nodes.
// 3. Negative regressions: an uncommitted backup rejects an un-quorumed (< M preparations) conflicting RecoveryMessage,
//    rejects a conflicting RecoveryMessage when ViewChanging=true, and never emits a duplicate PrepareResponse.

using Akka.Actor;
using Akka.Pattern;
using Microsoft.Extensions.Configuration;
using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.IO;
using Neo.Ledger;
using Neo.Network.P2P;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.DBFTPlugin.Consensus;
using Neo.Plugins.DBFTPlugin.Messages;
using Neo.Plugins.DBFTPlugin.Types;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using System.Collections.Concurrent;
using System.Reflection;

namespace Neo.Plugins.DBFTPlugin.Tests;

[TestClass]
public class UT_DBFT_EquivocationFixVerification
{
    private sealed class RealKeySigner(KeyPair keyPair) : ISigner
    {
        public bool ContainsSignable(ECPoint publicKey) => publicKey.Equals(keyPair.PublicKey);

        public Witness SignExtensiblePayload(ExtensiblePayload payload, DataCache dataCache, uint network)
        {
            var sig = Crypto.Sign(payload.GetSignData(network), keyPair.PrivateKey);
            using var sb = new ScriptBuilder();
            sb.EmitPush(sig);
            return new Witness
            {
                InvocationScript = sb.ToArray(),
                VerificationScript = Contract.CreateSignatureRedeemScript(keyPair.PublicKey)
            };
        }

        public ReadOnlyMemory<byte> SignBlock(Block block, ECPoint publicKey, uint network)
        {
            if (!publicKey.Equals(keyPair.PublicKey)) throw new SignException("key mismatch");
            return Crypto.Sign(block.GetSignData(network), keyPair.PrivateKey);
        }
    }

    private sealed class InterceptLocalNodeActor(int nodeIndex, Action<int, object> onMessage) : UntypedActor
    {
        protected override void OnReceive(object message) => onMessage(nodeIndex, message);
    }

    private sealed class InterceptTaskManagerActor(int nodeIndex, Action<int, object> onTaskMessage) : UntypedActor
    {
        protected override void OnReceive(object message) => onTaskMessage(nodeIndex, message);
    }

    private sealed class RelayObserverActor(int nodeIndex, Action<int, Blockchain.RelayResult> onRelay) : UntypedActor
    {
        protected override void PreStart() => Context.System.EventStream.Subscribe(Self, typeof(Blockchain.RelayResult));

        protected override void OnReceive(object message)
        {
            if (message is Blockchain.RelayResult rr)
                onRelay(nodeIndex, rr);
        }
    }

    private sealed class WiredConsensusService : ConsensusService
    {
        public WiredConsensusService(
            NeoSystem sys,
            DbftSettings dbft,
            ISigner signer,
            IActorRef localNodeInterceptor,
            IActorRef taskManagerInterceptor,
            Action<ConsensusService> onCreated)
            : base(sys, dbft, signer)
        {
            typeof(ConsensusService).GetField("localNode", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(this, localNodeInterceptor);
            typeof(ConsensusService).GetField("taskManager", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(this, taskManagerInterceptor);
            onCreated(this);
        }
    }

    private sealed class IsolatedStoreProvider(MemoryStore chainStore, MemoryStore consensusStore) : IStoreProvider
    {
        public string Name => "FixVerifyMemoryStore";
        public IStore GetStore(string? path) => string.IsNullOrEmpty(path) ? chainStore : consensusStore;
    }

    private sealed class VerifyCluster : IDisposable
    {
        public int N { get; }
        public int F => (N - 1) / 3;
        public int M => N - F;
        public KeyPair[] Keys { get; }
        public ECPoint[] PubKeys { get; }
        public ProtocolSettings Settings { get; }
        public DbftSettings DbftSettings { get; }
        public NeoSystem[] Systems { get; }
        public RealKeySigner[] Signers { get; }
        public IActorRef[] ConsensusActors { get; }
        public ConsensusService[] ConsensusInstances { get; }
        private readonly IActorRef[] _localBridges;
        private readonly IActorRef[] _taskBridges;

        private readonly ConcurrentDictionary<(int, UInt256), byte> _knownPerNode = new();
        public readonly ConcurrentDictionary<UInt256, Transaction> NetworkTxPool = new();
        public readonly ConcurrentBag<(int Validator, uint Height, byte View, UInt256 PrepHash)> EmittedPrepareResponses = [];
        public volatile int RecoveryIsolatedNode = -1;
        public volatile int BlockIsolatedNode = -1;
        public volatile int ViewChangeIsolatedNode = -1;
        public int SuppressedRecoveryMessages;
        public int SuppressedBlocks;
        public volatile bool Disposed;

        public VerifyCluster(int n, uint networkMagic, uint msPerBlock = 150)
        {
            N = n;
            Keys = new KeyPair[n];
            for (int i = 0; i < n; i++)
            {
                var priv = new byte[32];
                priv[0] = (byte)(0x71 + i);
                priv[31] = (byte)(0x40 + i);
                priv[10] = (byte)n;
                Keys[i] = new KeyPair(priv);
            }
            Array.Sort(Keys, (a, b) => a.PublicKey.CompareTo(b.PublicKey));
            PubKeys = Keys.Select(k => k.PublicKey).ToArray();

            Settings = ProtocolSettings.Default with
            {
                Network = networkMagic,
                StandbyCommittee = PubKeys,
                ValidatorsCount = n,
                MillisecondsPerBlock = msPerBlock,
                SeedList = []
            };

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ApplicationConfiguration:DBFTPlugin:RecoveryLogs"] = "ConsensusState",
                    ["ApplicationConfiguration:DBFTPlugin:IgnoreRecoveryLogs"] = "false",
                    ["ApplicationConfiguration:DBFTPlugin:AutoStart"] = "false",
                    ["ApplicationConfiguration:DBFTPlugin:MaxBlockSize"] = "262144",
                    ["ApplicationConfiguration:DBFTPlugin:MaxBlockSystemFee"] = "150000000000"
                })
                .Build();
            DbftSettings = new DbftSettings(config.GetSection("ApplicationConfiguration:DBFTPlugin"));

            Systems = new NeoSystem[n];
            Signers = new RealKeySigner[n];
            ConsensusActors = new IActorRef[n];
            ConsensusInstances = new ConsensusService[n];
            _localBridges = new IActorRef[n];
            _taskBridges = new IActorRef[n];

            for (int i = 0; i < n; i++)
            {
                int idx = i;
                Systems[idx] = new NeoSystem(Settings, new IsolatedStoreProvider(new MemoryStore(), new MemoryStore()));
                Signers[idx] = new RealKeySigner(Keys[idx]);
                var localBridge = Systems[idx].ActorSystem.ActorOf(
                    Props.Create(() => new InterceptLocalNodeActor(idx, OnLocalNodeMessage)),
                    $"verify-bridge-{idx}-{Guid.NewGuid():N}");
                var taskBridge = Systems[idx].ActorSystem.ActorOf(
                    Props.Create(() => new InterceptTaskManagerActor(idx, OnTaskManagerMessage)),
                    $"verify-task-{idx}-{Guid.NewGuid():N}");
                Systems[idx].ActorSystem.ActorOf(
                    Props.Create(() => new RelayObserverActor(idx, OnRelayResult)),
                    $"verify-obs-{idx}-{Guid.NewGuid():N}");
                _localBridges[idx] = localBridge;
                _taskBridges[idx] = taskBridge;
                CreateConsensusActor(idx);
            }
        }

        private void CreateConsensusActor(int idx)
        {
            Action<ConsensusService> reg = svc => ConsensusInstances[idx] = svc;
            ConsensusActors[idx] = Systems[idx].ActorSystem.ActorOf(
                Props.Create(() => new WiredConsensusService(Systems[idx], DbftSettings, Signers[idx], _localBridges[idx], _taskBridges[idx], reg)),
                $"verify-consensus-{idx}-{Guid.NewGuid():N}");
        }

        public void RestartValidator(int idx)
        {
            Assert.IsTrue(ConsensusActors[idx].GracefulStop(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            ConsensusInstances[idx] = null!;
            CreateConsensusActor(idx);
            ConsensusActors[idx].Tell(new ConsensusService.Start());
        }

        public void DeliverToNode(int to, ExtensiblePayload payload)
        {
            if (Disposed) return;
            if (_knownPerNode.TryAdd((to, payload.Hash), 1))
            {
                var clone = payload.ToArray().AsSerializable<ExtensiblePayload>();
                Systems[to].Blockchain.Tell(clone);
            }
        }

        private void OnTaskManagerMessage(int fromIndex, object message)
        {
            if (Disposed) return;
            if (message is TaskManager.RestartTasks restart && restart.Payload.Type == InventoryType.TX)
            {
                // Simulate peer serving requested missing transactions back to ConsensusService via OnTransaction.
                _ = Task.Run(async () =>
                {
                    await Task.Delay(20);
                    if (Disposed) return;
                    foreach (var hash in restart.Payload.Hashes)
                    {
                        if (NetworkTxPool.TryGetValue(hash, out var tx))
                        {
                            var txClone = tx.ToArray().AsSerializable<Transaction>();
                            ConsensusActors[fromIndex].Tell(txClone);
                        }
                    }
                });
            }
        }

        private void OnLocalNodeMessage(int fromIndex, object message)
        {
            if (Disposed) return;
            if (message is LocalNode.SendDirectly direct && direct.Inventory is ExtensiblePayload payload)
            {
                var consensusMsg = ConsensusMessage.DeserializeFrom(payload.Data);
                if (consensusMsg is PrepareResponse pr)
                    EmittedPrepareResponses.Add((fromIndex, pr.BlockIndex, pr.ViewNumber, pr.PreparationHash));

                for (int to = 0; to < N; to++)
                {
                    if (to == 1) continue;
                    if (to == RecoveryIsolatedNode && consensusMsg is RecoveryMessage)
                    {
                        Interlocked.Increment(ref SuppressedRecoveryMessages);
                        continue;
                    }
                    DeliverToNode(to, payload);
                }
            }
        }

        private void OnRelayResult(int nodeIdx, Blockchain.RelayResult rr)
        {
            if (Disposed || rr.Result != VerifyResult.Succeed) return;
            if (rr.Inventory is ExtensiblePayload ep)
            {
                if (nodeIdx == ViewChangeIsolatedNode && ConsensusMessage.DeserializeFrom(ep.Data) is ChangeView)
                    return;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(15);
                    if (Disposed) return;
                    for (int to = 0; to < N; to++)
                    {
                        if (to == 1 || to == nodeIdx) continue;
                        if (to == RecoveryIsolatedNode && ConsensusMessage.DeserializeFrom(ep.Data) is RecoveryMessage)
                        {
                            Interlocked.Increment(ref SuppressedRecoveryMessages);
                            continue;
                        }
                        DeliverToNode(to, ep);
                    }
                });
            }
            else if (rr.Inventory is Block blk)
            {
                for (int to = 0; to < N; to++)
                {
                    if (to == 1 || to == nodeIdx) continue;
                    if (to == BlockIsolatedNode)
                    {
                        Interlocked.Increment(ref SuppressedBlocks);
                        continue;
                    }
                    Systems[to].Blockchain.Tell(blk.ToArray().AsSerializable<Block>());
                }
            }
        }

        public ExtensiblePayload SignPrepareRequest(int primaryIndex, uint height, byte view, ulong nonce, ulong ts, UInt256[]? txHashes = null)
        {
            var pr = new PrepareRequest
            {
                BlockIndex = height,
                ValidatorIndex = (byte)primaryIndex,
                ViewNumber = view,
                Version = 0,
                PrevHash = NativeContract.Ledger.GetBlockHash(Systems[0].StoreView, height - 1)!,
                Timestamp = ts,
                Nonce = nonce,
                TransactionHashes = txHashes ?? []
            };
            var ep = new ExtensiblePayload
            {
                Category = "dBFT",
                ValidBlockStart = 0,
                ValidBlockEnd = height,
                Sender = Contract.CreateSignatureRedeemScript(PubKeys[primaryIndex]).ToScriptHash(),
                Data = pr.ToArray(),
                Witness = Witness.Empty
            };
            ep.Witness = Signers[primaryIndex].SignExtensiblePayload(ep, Systems[0].StoreView, Settings.Network);
            return ep;
        }

        public ExtensiblePayload SignPrepareResponse(int validatorIndex, uint height, byte view, UInt256 prepHash)
        {
            var resp = new PrepareResponse
            {
                BlockIndex = height,
                ValidatorIndex = (byte)validatorIndex,
                ViewNumber = view,
                PreparationHash = prepHash
            };
            var ep = new ExtensiblePayload
            {
                Category = "dBFT",
                ValidBlockStart = 0,
                ValidBlockEnd = height,
                Sender = Contract.CreateSignatureRedeemScript(PubKeys[validatorIndex]).ToScriptHash(),
                Data = resp.ToArray(),
                Witness = Witness.Empty
            };
            ep.Witness = Signers[validatorIndex].SignExtensiblePayload(ep, Systems[0].StoreView, Settings.Network);
            return ep;
        }

        public ExtensiblePayload SignChangeView(int validatorIndex, uint height, byte view)
        {
            var changeView = new ChangeView
            {
                BlockIndex = height,
                ValidatorIndex = (byte)validatorIndex,
                ViewNumber = view,
                Timestamp = TimeProvider.Current.UtcNow.ToTimestampMS(),
                Reason = ChangeViewReason.Timeout
            };
            var ep = new ExtensiblePayload
            {
                Category = "dBFT",
                ValidBlockStart = 0,
                ValidBlockEnd = height,
                Sender = Contract.CreateSignatureRedeemScript(PubKeys[validatorIndex]).ToScriptHash(),
                Data = changeView.ToArray(),
                Witness = Witness.Empty
            };
            ep.Witness = Signers[validatorIndex].SignExtensiblePayload(ep, Systems[0].StoreView, Settings.Network);
            return ep;
        }

        public ExtensiblePayload SignRecoveryMessage(int senderIndex, RecoveryMessage recovery)
        {
            recovery.BlockIndex = 1;
            recovery.ValidatorIndex = (byte)senderIndex;
            recovery.ViewNumber = 0;
            var ep = new ExtensiblePayload
            {
                Category = "dBFT",
                ValidBlockStart = 0,
                ValidBlockEnd = 1,
                Sender = Contract.CreateSignatureRedeemScript(PubKeys[senderIndex]).ToScriptHash(),
                Data = recovery.ToArray(),
                Witness = Witness.Empty
            };
            ep.Witness = Signers[senderIndex].SignExtensiblePayload(ep, Systems[0].StoreView, Settings.Network);
            return ep;
        }

        public Transaction CreateValidMultiSigTransaction(uint nonce)
        {
            // Genesis mints 52,000,000 GAS to the standby validators' M-of-N BFT multisig contract.
            var multiSig = Contract.CreateMultiSigContract(M, PubKeys);
            var tx = new Transaction
            {
                Version = 0,
                Nonce = nonce,
                SystemFee = 1_000_000,
                NetworkFee = 10_000_000,
                ValidUntilBlock = 100,
                Signers = [new Signer { Account = multiSig.ScriptHash, Scopes = WitnessScope.CalledByEntry }],
                Attributes = [],
                Script = new byte[] { (byte)OpCode.PUSH1 },
                Witnesses = []
            };
            var sc = new ContractParametersContext(Systems[0].StoreView, tx, Settings.Network);
            for (int i = 0; i < M; i++)
            {
                var sig = Crypto.Sign(tx.GetSignData(Settings.Network), Keys[i].PrivateKey);
                sc.AddSignature(multiSig, PubKeys[i], sig);
            }
            tx.Witnesses = sc.GetWitnesses();
            return tx;
        }

        public ConsensusContext GetContext(int idx) =>
            (ConsensusContext)typeof(ConsensusService).GetField("context", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(ConsensusInstances[idx])!;

        public uint GetHeight(int idx) => NativeContract.Ledger.CurrentIndex(Systems[idx].StoreView);

        public void Dispose()
        {
            Disposed = true;
            for (int i = 0; i < N; i++)
                try { Systems[i].Dispose(); } catch { }
        }
    }

    [TestMethod]
    public void AfterPatch_SevenNode_SingleByzantinePrimary_Equivocation_RecoversAndAdvancesWithoutFork()
    {
        using var cluster = new VerifyCluster(n: 7, networkMagic: 5195088u, msPerBlock: 250);
        int[] honest = [0, 2, 3, 4, 5, 6];
        foreach (var i in honest)
            cluster.ConsensusActors[i].Tell(new ConsensusService.Start());
        Thread.Sleep(150);

        ulong ts = Math.Max(TimeProvider.Current.UtcNow.ToTimestampMS(), cluster.Systems[0].GenesisBlock.Timestamp + 10);
        var prA = cluster.SignPrepareRequest(primaryIndex: 1, height: 1, view: 0, nonce: 0xAAAA, ts: ts);
        var prB = cluster.SignPrepareRequest(primaryIndex: 1, height: 1, view: 0, nonce: 0xBBBB, ts: ts + 1);

        foreach (var i in new[] { 0, 2 })
            cluster.DeliverToNode(i, prA);
        foreach (var i in new[] { 3, 4, 5, 6 })
            cluster.DeliverToNode(i, prB);

        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline && !honest.All(i => cluster.GetHeight(i) >= 3))
            Thread.Sleep(30);

        Console.WriteLine("=== AFTER-PATCH EQUIVOCATION RECOVERY ===");
        foreach (var i in honest)
            Console.WriteLine($"  Node {i}: Height={cluster.GetHeight(i)}, Block1Nonce=0x{NativeContract.Ledger.GetBlock(cluster.Systems[i].StoreView, 1)?.Nonce:X}");

        // 1. All 6 honest nodes recovered, committed prB (Nonce=0xBBBB) at Block 1, and advanced to Height >= 3.
        foreach (var i in honest)
        {
            Assert.IsGreaterThanOrEqualTo(3u, cluster.GetHeight(i), $"Node {i} failed to recover and reach height 3");
            var b1 = NativeContract.Ledger.GetBlock(cluster.Systems[i].StoreView, 1);
            Assert.IsNotNull(b1);
            Assert.AreEqual(0xBBBBul, b1.Nonce, $"Node {i} did not commit quorum proposal prB");
        }

        // 2. Zero fork across all honest nodes for heights 1..3.
        for (uint h = 1; h <= 3; h++)
        {
            var expectedHash = NativeContract.Ledger.GetBlockHash(cluster.Systems[0].StoreView, h);
            Assert.IsNotNull(expectedHash);
            foreach (var i in honest)
                Assert.AreEqual(expectedHash, NativeContract.Ledger.GetBlockHash(cluster.Systems[i].StoreView, h), $"Fork detected at height {h}");
        }

        // 3. Guardrail 4 invariant: NO honest validator EVER emitted duplicate PrepareResponse in (Height=1, View=0).
        var height1View0Responses = cluster.EmittedPrepareResponses
            .Where(r => r.Height == 1 && r.View == 0)
            .GroupBy(r => r.Validator)
            .ToDictionary(g => g.Key, g => g.ToList());
        foreach (var kv in height1View0Responses)
            Assert.AreEqual(1, kv.Value.Count, $"Validator {kv.Key} emitted {kv.Value.Count} PrepareResponses in (Height=1, View=0)!");
        foreach (var i in new[] { 0, 2 })
        {
            Assert.IsTrue(height1View0Responses.TryGetValue(i, out var emitted), $"Minority node {i} expected 1 initial PrepareResponse(prA)");
            Assert.AreEqual(1, emitted.Count);
            Assert.AreEqual(prA.Hash, emitted[0].PrepHash, $"Minority node {i} must not emit PrepareResponse(prB)");
        }
    }

    [TestMethod]
    public void AfterPatch_SevenNode_EquivocationWithNonEmptyTransactions_ValidatesAndCommitsSafely()
    {
        using var cluster = new VerifyCluster(n: 7, networkMagic: 5195089u, msPerBlock: 250);
        int[] honest = [0, 2, 3, 4, 5, 6];

        // Create a real signed Neo N3 transaction and pre-populate ONLY {3,4,5,6}'s mempools (missing from {0,2}!).
        var txB = cluster.CreateValidMultiSigTransaction(nonce: 0x12345u);
        cluster.NetworkTxPool[txB.Hash] = txB;
        foreach (var i in new[] { 3, 4, 5, 6 })
        {
            var verify = cluster.Systems[i].MemPool.TryAdd(txB.ToArray().AsSerializable<Transaction>(), cluster.Systems[i].StoreView);
            Assert.AreEqual(VerifyResult.Succeed, verify, $"Node {i} failed to add valid txB to MemPool: {verify}");
        }

        foreach (var i in honest)
            cluster.ConsensusActors[i].Tell(new ConsensusService.Start());
        Thread.Sleep(150);

        ulong ts = Math.Max(TimeProvider.Current.UtcNow.ToTimestampMS(), cluster.Systems[0].GenesisBlock.Timestamp + 10);
        // prA is empty (MerkleRoot = UInt256.Zero); prB contains txB (MerkleRoot = txB.Hash).
        var prA = cluster.SignPrepareRequest(primaryIndex: 1, height: 1, view: 0, nonce: 0xAAAA, ts: ts, txHashes: []);
        var prB = cluster.SignPrepareRequest(primaryIndex: 1, height: 1, view: 0, nonce: 0xBBBB, ts: ts + 1, txHashes: [txB.Hash]);

        foreach (var i in new[] { 0, 2 })
            cluster.DeliverToNode(i, prA);
        foreach (var i in new[] { 3, 4, 5, 6 })
            cluster.DeliverToNode(i, prB);

        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < deadline && !honest.All(i => cluster.GetHeight(i) >= 3))
            Thread.Sleep(30);

        Console.WriteLine("=== AFTER-PATCH NON-EMPTY TX EQUIVOCATION RECOVERY ===");
        foreach (var i in honest)
        {
            var b1 = NativeContract.Ledger.GetBlock(cluster.Systems[i].StoreView, 1);
            Console.WriteLine($"  Node {i}: Height={cluster.GetHeight(i)}, Block1Nonce=0x{b1?.Nonce:X}, Block1TxCount={b1?.Transactions.Length}");
            Assert.IsGreaterThanOrEqualTo(3u, cluster.GetHeight(i), $"Node {i} failed to reach height 3");
            Assert.IsNotNull(b1);
            Assert.AreEqual(0xBBBBul, b1.Nonce);
            Assert.AreEqual(1, b1.Transactions.Length);
            Assert.AreEqual(txB.Hash, b1.Transactions[0].Hash);
        }

        // Zero duplicate PrepareResponse on {0,2} even after fetching missing txB asynchronously via OnTransaction!
        foreach (var i in new[] { 0, 2 })
        {
            var emitted = cluster.EmittedPrepareResponses.Where(r => r.Validator == i && r.Height == 1 && r.View == 0).ToList();
            Assert.AreEqual(1, emitted.Count, $"Node {i} emitted duplicate PrepareResponse after missing-tx recovery!");
            Assert.AreEqual(prA.Hash, emitted[0].PrepHash);
        }
    }

    [TestMethod]
    public void SevenNode_SelectiveRecoveryDelivery_DifferentViewsConvergeWithoutFork()
    {
        using var cluster = new VerifyCluster(n: 7, networkMagic: 5195092u, msPerBlock: 1000);
        int[] honest = [0, 2, 3, 4, 5, 6];
        cluster.RecoveryIsolatedNode = 2;
        cluster.BlockIsolatedNode = 2;
        cluster.ViewChangeIsolatedNode = 2;
        foreach (var i in honest)
            cluster.ConsensusActors[i].Tell(new ConsensusService.Start());
        Thread.Sleep(150);

        ulong ts = Math.Max(TimeProvider.Current.UtcNow.ToTimestampMS(), cluster.Systems[0].GenesisBlock.Timestamp + 10);
        var prA = cluster.SignPrepareRequest(1, 1, 0, 0xAAAA, ts);
        var prB = cluster.SignPrepareRequest(1, 1, 0, 0xBBBB, ts + 1);
        foreach (var i in new[] { 0, 2 }) cluster.DeliverToNode(i, prA);
        foreach (var i in new[] { 3, 4, 5, 6 }) cluster.DeliverToNode(i, prB);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline &&
            !honest.All(i => cluster.EmittedPrepareResponses.Any(r => r.Validator == i && r.Height == 1 && r.View == 0)))
            Thread.Sleep(10);
        Assert.IsTrue(honest.All(i => cluster.EmittedPrepareResponses.Any(r => r.Validator == i && r.Height == 1 && r.View == 0)),
            "The equivocation split was not established");

        // Deliver a quorum of signed ChangeView messages only to node 2, modelling
        // different message delivery order between peers.
        foreach (var i in new[] { 1, 3, 4, 5, 6 })
            cluster.DeliverToNode(2, cluster.SignChangeView(i, 1, 0));
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && cluster.GetContext(2).ViewNumber == 0)
            Thread.Sleep(10);
        Assert.AreEqual((byte)1, cluster.GetContext(2).ViewNumber, "Node 2 did not enter the next view");
        Assert.AreEqual((byte)0, cluster.GetContext(0).ViewNumber, "The other minority validator should still be in view 0");
        Assert.AreEqual(0u, cluster.GetHeight(2), "Node 2 received a block while isolated");

        // Node 0 gets the quorum recovery and supplies the fifth honest Commit. Node 2
        // receives no RecoveryMessage or block until the views have diverged.
        int[] committing = [0, 3, 4, 5, 6];
        deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !committing.All(i => cluster.GetHeight(i) >= 2))
            Thread.Sleep(30);
        foreach (var i in committing)
            Assert.IsGreaterThanOrEqualTo(2u, cluster.GetHeight(i), $"Node {i} did not advance");
        Assert.IsGreaterThan(0, cluster.SuppressedRecoveryMessages, "The test did not isolate RecoveryMessage delivery");
        Assert.IsGreaterThan(0, cluster.SuppressedBlocks, "The test did not delay block delivery");
        Assert.AreEqual(0u, cluster.GetHeight(2));

        cluster.BlockIsolatedNode = -1;
        for (uint h = 1; h <= 2; h++)
        {
            var block = NativeContract.Ledger.GetBlock(cluster.Systems[3].StoreView, h);
            Assert.IsNotNull(block);
            cluster.Systems[2].Blockchain.Tell(block.ToArray().AsSerializable<Block>());
            deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && cluster.GetHeight(2) < h)
                Thread.Sleep(10);
            Assert.IsGreaterThanOrEqualTo(h, cluster.GetHeight(2), $"Node 2 did not accept block {h}");
        }

        for (uint h = 1; h <= 2; h++)
        {
            var expected = NativeContract.Ledger.GetBlockHash(cluster.Systems[3].StoreView, h);
            foreach (var i in honest)
                Assert.AreEqual(expected, NativeContract.Ledger.GetBlockHash(cluster.Systems[i].StoreView, h),
                    $"Fork at height {h} on node {i}");
        }
        Assert.AreEqual(0xBBBBul, NativeContract.Ledger.GetBlock(cluster.Systems[2].StoreView, 1)!.Nonce);
        foreach (var group in cluster.EmittedPrepareResponses.Where(r => r.Height == 1 && r.View == 0).GroupBy(r => r.Validator))
            Assert.HasCount(1, group.ToArray(), $"Validator {group.Key} sent duplicate PrepareResponse");
    }

    [TestMethod]
    public void RestartBeforeCommit_DoesNotSendSecondPrepareResponseForSameRound()
    {
        using var cluster = new VerifyCluster(n: 7, networkMagic: 5195091u, msPerBlock: 5000);
        cluster.ConsensusActors[0].Tell(new ConsensusService.Start());

        ulong ts = Math.Max(TimeProvider.Current.UtcNow.ToTimestampMS(), cluster.Systems[0].GenesisBlock.Timestamp + 10);
        var prA = cluster.SignPrepareRequest(1, 1, 0, 0xAAAA, ts);
        var prB = cluster.SignPrepareRequest(1, 1, 0, 0xBBBB, ts + 1);
        cluster.DeliverToNode(0, prA);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline &&
            !cluster.EmittedPrepareResponses.Any(r => r.Validator == 0 && r.Height == 1 && r.View == 0))
            Thread.Sleep(10);

        var beforeRestart = cluster.GetContext(0);
        Assert.IsTrue(beforeRestart.ResponseSent);
        Assert.IsFalse(beforeRestart.CommitSent, "The validator must restart before sending Commit");
        Assert.IsTrue(beforeRestart.HasSentPrepareResponse(1, 0));

        cluster.RestartValidator(0);

        var responses = new[] { 3, 4, 5, 6 }
            .Select(i => cluster.SignPrepareResponse(i, 1, 0, prB.Hash))
            .ToDictionary(p => ((PrepareResponse)ConsensusMessage.DeserializeFrom(p.Data)).ValidatorIndex);
        var recovery = new RecoveryMessage
        {
            ChangeViewMessages = new Dictionary<byte, RecoveryMessage.ChangeViewPayloadCompact>(),
            PrepareRequestMessage = (PrepareRequest)ConsensusMessage.DeserializeFrom(prB.Data),
            PreparationHash = null,
            PreparationMessages = new Dictionary<byte, RecoveryMessage.PreparationPayloadCompact>
            {
                [1] = new() { ValidatorIndex = 1, InvocationScript = prB.Witness.InvocationScript }
            },
            CommitMessages = new Dictionary<byte, RecoveryMessage.CommitPayloadCompact>()
        };
        foreach (var (index, response) in responses)
            recovery.PreparationMessages[index] = new() { ValidatorIndex = index, InvocationScript = response.Witness.InvocationScript };
        cluster.DeliverToNode(0, cluster.SignRecoveryMessage(3, recovery));

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !cluster.GetContext(0).CommitSent)
            Thread.Sleep(10);

        Assert.IsTrue(cluster.GetContext(0).CommitSent, "The restarted validator failed to process the quorum proposal");
        var emitted = cluster.EmittedPrepareResponses.Where(r => r.Validator == 0 && r.Height == 1 && r.View == 0).ToArray();
        Assert.HasCount(1, emitted, "Restart emitted a second PrepareResponse in the same round");
        Assert.AreEqual(prA.Hash, emitted[0].PrepHash);
    }

    [TestMethod]
    public void AfterPatch_NegativeRegression_UnquorumedConflictingRecovery_IsRejectedAndNoDuplicateResponse()
    {
        using var cluster = new VerifyCluster(n: 7, networkMagic: 5195090u, msPerBlock: 5000);
        // Start ONLY Node 0 so we have deterministic direct control over its received messages.
        cluster.ConsensusActors[0].Tell(new ConsensusService.Start());
        Thread.Sleep(80);

        ulong ts = Math.Max(TimeProvider.Current.UtcNow.ToTimestampMS(), cluster.Systems[0].GenesisBlock.Timestamp + 10);
        var prA = cluster.SignPrepareRequest(primaryIndex: 1, height: 1, view: 0, nonce: 0xAAAA, ts: ts);
        var prB = cluster.SignPrepareRequest(primaryIndex: 1, height: 1, view: 0, nonce: 0xBBBB, ts: ts + 1);

        // Node 0 accepts prA and emits PrepareResponse(prA).
        cluster.DeliverToNode(0, prA);
        Thread.Sleep(150);

        var ctx0 = cluster.GetContext(0);
        Assert.IsTrue(ctx0.RequestSentOrReceived);
        Assert.AreEqual(0xAAAAul, ctx0.Block.Nonce);
        Assert.IsTrue(ctx0.ResponseSent);

        // Craft a conflicting RecoveryMessage carrying prB + ONLY 3 PrepareResponses (total 4 < M=5).
        var resp3 = cluster.SignPrepareResponse(3, 1, 0, prB.Hash);
        var resp4 = cluster.SignPrepareResponse(4, 1, 0, prB.Hash);
        var resp5 = cluster.SignPrepareResponse(5, 1, 0, prB.Hash);
        var prBMsg = (PrepareRequest)ConsensusMessage.DeserializeFrom(prB.Data);

        var underQuorumRecovery = new RecoveryMessage
        {
            ChangeViewMessages = new Dictionary<byte, RecoveryMessage.ChangeViewPayloadCompact>(),
            PrepareRequestMessage = prBMsg,
            PreparationHash = null,
            PreparationMessages = new Dictionary<byte, RecoveryMessage.PreparationPayloadCompact>
            {
                [1] = new() { ValidatorIndex = 1, InvocationScript = prB.Witness.InvocationScript },
                [3] = new() { ValidatorIndex = 3, InvocationScript = resp3.Witness.InvocationScript },
                [4] = new() { ValidatorIndex = 4, InvocationScript = resp4.Witness.InvocationScript },
                [5] = new() { ValidatorIndex = 5, InvocationScript = resp5.Witness.InvocationScript }
            },
            CommitMessages = new Dictionary<byte, RecoveryMessage.CommitPayloadCompact>()
        };
        var recoveryPayload = cluster.SignRecoveryMessage(3, underQuorumRecovery);
        cluster.DeliverToNode(0, recoveryPayload);
        Thread.Sleep(200);

        // Node 0 MUST reject the under-quorum (4 < 5) conflicting proposal, retain prA, and emit zero duplicate PrepareResponse.
        Assert.AreEqual(0xAAAAul, ctx0.Block.Nonce, "Node 0 switched on under-quorum (< M) conflicting RecoveryMessage!");
        Assert.IsFalse(ctx0.CommitSent, "Node 0 committed on under-quorum conflicting RecoveryMessage!");
        var emitted = cluster.EmittedPrepareResponses.Where(r => r.Validator == 0 && r.Height == 1 && r.View == 0).ToList();
        Assert.AreEqual(1, emitted.Count, "Node 0 emitted duplicate PrepareResponse!");
        Assert.AreEqual(prA.Hash, emitted[0].PrepHash);

        // Also verify Guardrail 2: once Node 0 enters ViewChanging=true, even a full M=5 quorum conflicting RecoveryMessage
        // in View 0 MUST NOT cause a cross-view commit switch.
        ctx0.MakeChangeView(ChangeViewReason.Timeout);
        Assert.IsTrue(ctx0.ViewChanging, "Expected Node 0 to be in ViewChanging state");

        var resp6 = cluster.SignPrepareResponse(6, 1, 0, prB.Hash);
        var fullQuorumRecovery = new RecoveryMessage
        {
            ChangeViewMessages = new Dictionary<byte, RecoveryMessage.ChangeViewPayloadCompact>(),
            PrepareRequestMessage = prBMsg,
            PreparationHash = null,
            PreparationMessages = new Dictionary<byte, RecoveryMessage.PreparationPayloadCompact>
            {
                [1] = new() { ValidatorIndex = 1, InvocationScript = prB.Witness.InvocationScript },
                [3] = new() { ValidatorIndex = 3, InvocationScript = resp3.Witness.InvocationScript },
                [4] = new() { ValidatorIndex = 4, InvocationScript = resp4.Witness.InvocationScript },
                [5] = new() { ValidatorIndex = 5, InvocationScript = resp5.Witness.InvocationScript },
                [6] = new() { ValidatorIndex = 6, InvocationScript = resp6.Witness.InvocationScript }
            },
            CommitMessages = new Dictionary<byte, RecoveryMessage.CommitPayloadCompact>()
        };
        cluster.DeliverToNode(0, cluster.SignRecoveryMessage(4, fullQuorumRecovery));
        Thread.Sleep(200);

        Assert.AreEqual(0xAAAAul, ctx0.Block.Nonce, "Node 0 switched conflicting proposal while ViewChanging=true!");
        Assert.IsFalse(ctx0.CommitSent, "Node 0 committed in View 0 while ViewChanging=true!");
        emitted = cluster.EmittedPrepareResponses.Where(r => r.Validator == 0 && r.Height == 1 && r.View == 0).ToList();
        Assert.AreEqual(1, emitted.Count, "Node 0 emitted duplicate PrepareResponse while ViewChanging=true!");
    }
}
