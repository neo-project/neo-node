// Copyright (C) 2015-2026 The Neo Project.
//
// UT_DBFT_NonCanonicalValidityRange.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable
// A signed non-canonical validity range passes core verification but must be rejected
// before it can create an unrecoverable PrepareRequest. A canonical follow-up must finalize.

using Akka.Actor;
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
public class UT_DBFT_NonCanonicalValidityRange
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

        private readonly ConcurrentDictionary<(int, UInt256), byte> _knownPerNode = new();
        public readonly ConcurrentDictionary<UInt256, Transaction> NetworkTxPool = new();
        public readonly ConcurrentBag<(int Validator, uint Height, byte View, UInt256 PrepHash)> EmittedPrepareResponses = [];
        public readonly ConcurrentBag<(int Validator, UInt256 Hash, VerifyResult Result)> RelayResults = [];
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
                Action<ConsensusService> reg = svc => ConsensusInstances[idx] = svc;
                ConsensusActors[idx] = Systems[idx].ActorSystem.ActorOf(
                    Props.Create(() => new WiredConsensusService(Systems[idx], DbftSettings, Signers[idx], localBridge, taskBridge, reg)),
                    $"verify-consensus-{idx}-{Guid.NewGuid():N}");
            }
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
                    if (to != 1)
                        DeliverToNode(to, payload);
                }
            }
        }

        private void OnRelayResult(int nodeIdx, Blockchain.RelayResult rr)
        {
            if (Disposed) return;
            if (rr.Inventory is ExtensiblePayload received)
                RelayResults.Add((nodeIdx, received.Hash, rr.Result));
            if (rr.Result != VerifyResult.Succeed) return;
            if (rr.Inventory is ExtensiblePayload ep)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(15);
                    if (Disposed) return;
                    for (int to = 0; to < N; to++)
                    {
                        if (to != 1 && to != nodeIdx)
                            DeliverToNode(to, ep);
                    }
                });
            }
            else if (rr.Inventory is Block blk)
            {
                for (int to = 0; to < N; to++)
                {
                    if (to != 1 && to != nodeIdx)
                        Systems[to].Blockchain.Tell(blk.ToArray().AsSerializable<Block>());
                }
            }
        }

        public ExtensiblePayload SignPrepareRequest(int primaryIndex, uint height, byte view, ulong nonce, ulong ts, UInt256[]? txHashes = null, uint? validBlockStart = null, uint? validBlockEnd = null)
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
                ValidBlockStart = validBlockStart ?? 0,
                ValidBlockEnd = validBlockEnd ?? height,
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
    public void AfterPatch_NonCanonicalValidityRange_IsRejectedBeforeItCanPoisonRecovery()
    {
        using var cluster = new VerifyCluster(n: 7, networkMagic: 5195091u, msPerBlock: 5000);
        int[] honest = [0, 2, 3, 4, 5, 6];
        foreach (int i in honest)
            cluster.ConsensusActors[i].Tell(new ConsensusService.Start());
        Thread.Sleep(150);

        ulong ts = Math.Max(TimeProvider.Current.UtcNow.ToTimestampMS(), cluster.Systems[0].GenesisBlock.Timestamp + 10);
        // At height 1, [0, 2) is accepted by the core but differs from the canonical [0, 1).
        var nonCanonical = cluster.SignPrepareRequest(1, 1, 0, 0xBAD, ts, validBlockEnd: 2);
        var compact = new RecoveryMessage
        {
            BlockIndex = 1,
            ViewNumber = 0,
            PrepareRequestMessage = (PrepareRequest)ConsensusMessage.DeserializeFrom(nonCanonical.Data),
            PreparationMessages = new Dictionary<byte, RecoveryMessage.PreparationPayloadCompact>
            {
                [1] = new() { ValidatorIndex = 1, InvocationScript = nonCanonical.Witness.InvocationScript }
            },
            ChangeViewMessages = new Dictionary<byte, RecoveryMessage.ChangeViewPayloadCompact>(),
            CommitMessages = new Dictionary<byte, RecoveryMessage.CommitPayloadCompact>()
        };
        var reconstructed = compact.GetPrepareRequestPayload(cluster.GetContext(0));
        Assert.IsNotNull(reconstructed);
        Assert.AreNotEqual(nonCanonical.Hash, reconstructed.Hash,
            "Recovery must not silently change the signed validity range.");

        foreach (int i in new[] { 0, 2, 3, 4 })
            cluster.DeliverToNode(i, nonCanonical);
        Assert.IsTrue(SpinWait.SpinUntil(() => new[] { 0, 2, 3, 4 }.All(i =>
            cluster.RelayResults.Any(r => r.Validator == i && r.Hash.Equals(nonCanonical.Hash) && r.Result == VerifyResult.Succeed)),
            TimeSpan.FromSeconds(5)), "The non-canonical payload must pass core verification to exercise the consensus guard.");
        Thread.Sleep(200);
        foreach (int i in new[] { 0, 2, 3, 4 })
        {
            Assert.IsFalse(cluster.GetContext(i).RequestSentOrReceived, $"Validator {i} accepted a non-canonical PrepareRequest.");
            Assert.IsFalse(cluster.GetContext(i).CommitSent, $"Validator {i} committed a non-canonical PrepareRequest.");
        }

        var canonical = cluster.SignPrepareRequest(1, 1, 0, 0xC0DE, ts + 1);
        foreach (int i in honest)
            cluster.DeliverToNode(i, canonical);
        Assert.IsTrue(SpinWait.SpinUntil(() => honest.All(i => cluster.GetHeight(i) >= 2), TimeSpan.FromSeconds(12)),
            "Honest validators should still finalize the canonical proposal.");
        foreach (int i in honest)
        {
            var block = NativeContract.Ledger.GetBlock(cluster.Systems[i].StoreView, 1);
            Assert.IsNotNull(block);
            Assert.AreEqual(0xC0DEul, block.Nonce);
        }
    }
}
