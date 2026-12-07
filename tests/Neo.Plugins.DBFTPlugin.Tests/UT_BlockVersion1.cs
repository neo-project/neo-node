// Copyright (C) 2015-2026 The Neo Project.
//
// UT_BlockVersion1.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms, with or without
// modifications are permitted.

using Akka.TestKit.MsTest;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.IO;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.DBFTPlugin.Consensus;
using Neo.Plugins.DBFTPlugin.Messages;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.VM.Types;
using Neo.Wallets;
using System.Numerics;
using System.Security.Cryptography;
using ECPoint = Neo.Cryptography.ECC.ECPoint;

#nullable enable annotations

namespace Neo.Plugins.DBFTPlugin.Tests;

/// <summary>
/// Covers the producing side of blocks of version 1, which the <c>Iara</c> hardfork introduces: the
/// header records the verification script of the next consensus node itself, and leaves it out when
/// the header before it records the same one. The witness of such a block leaves its verification
/// script out as well, as soon as the headers of the chain record the script of its own witness.
/// </summary>
[TestClass]
public class UT_BlockVersion1 : TestKit
{
    private const int ValidatorCount = 4;
    private const long BlockWitnessGas = 3_00000000L;

    /// <summary>The validators of the chain. Their keys are known here, so blocks are signed for real.</summary>
    private static readonly KeyPair[] s_keys = Enumerable.Range(1, ValidatorCount)
        .Select(i => new KeyPair(SHA256.HashData([(byte)i])))
        .ToArray();

    private static readonly ProtocolSettings s_protocol = MockProtocolSettings.Default with
    {
        StandbyCommittee = s_keys.Select(k => k.PublicKey).ToArray(),
        ValidatorsCount = ValidatorCount,
    };

    private NeoSystem neoSystem;

    [TestInitialize]
    public void Setup()
    {
        neoSystem = new NeoSystem(s_protocol, new MockMemoryStoreProvider(new MemoryStore()));
        // A header of version 1 records the state root of the block before it: the node computes it.
        neoSystem.AddService(new StateRootProvider());
    }

    [TestCleanup]
    public void Cleanup()
    {
        neoSystem?.Dispose();
        Shutdown();
    }

    /// <summary>The plugin settings, with the recovery logs off so that no store is created on disk.</summary>
    private static DbftSettings CreateSettings()
    {
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["PluginConfiguration:IgnoreRecoveryLogs"] = "true"
        }).Build();
        return new DbftSettings(config.GetSection("PluginConfiguration"));
    }

    /// <summary>
    /// A consensus context for the block after genesis, holding the commit payloads of every
    /// validator for view 0: everything <see cref="ConsensusContext.CreateBlock"/> needs.
    /// </summary>
    /// <param name="iaraAt">The height the <c>Iara</c> hardfork is scheduled for, or <see langword="uint.MaxValue"/>
    /// to leave it unscheduled.</param>
    private ConsensusContext CreateContext(uint iaraAt = uint.MaxValue)
    {
        if (iaraAt != uint.MaxValue)
        {
            using (var snapshot = neoSystem.GetSnapshotCache())
            {
                ActivateIara(snapshot, iaraAt);
                snapshot.Commit();
            }
        }

        ConsensusContext context = new(neoSystem, CreateSettings(), new KeySetSigner(s_keys));
        context.Reset(0);
        Assert.AreEqual(1u, context.Block.Index);
        Assert.AreEqual(ValidatorCount, context.Validators.Length);
        // Set the way the primary sets it when it fills the block.
        context.Block.Header.Timestamp = context.PrevHeader.Timestamp + (ulong)context.TimePerBlock.TotalMilliseconds;

        context.TransactionHashes = [];
        context.Transactions = new Dictionary<UInt256, Transaction>();
        Assert.IsNotNull(context.EnsureHeader());
        for (int i = 0; i < ValidatorCount; i++)
        {
            ExtensiblePayload payload = context.CreatePayload(new Commit
            {
                BlockIndex = context.Block.Index,
                ValidatorIndex = (byte)i,
                ViewNumber = 0,
                // Signed by the key of this validator; the validators are listed in the order of their
                // public keys, which is not the order the keys were created in.
                Signature = context.Block.Sign(s_keys.First(k => k.PublicKey.Equals(context.Validators[i])), s_protocol.Network)
            });
            // The payload itself is signed as well, the way the node of the validator does it.
            KeyPair key = s_keys.First(k => k.PublicKey.Equals(context.Validators[i]));
            using ScriptBuilder sb = new();
            sb.EmitPush(payload.Sign(key, s_protocol.Network));
            payload.Witness = new Witness
            {
                InvocationScript = sb.ToArray(),
                VerificationScript = Contract.CreateSignatureRedeemScript(key.PublicKey)
            };
            context.CommitPayloads[i] = payload;
        }
        return context;
    }

    /// <summary>
    /// Records in the state of the chain that the <c>Iara</c> hardfork starts at <paramref name="height"/>,
    /// the way the committee schedules a hardfork on chain.
    /// </summary>
    private static void ActivateIara(DataCache snapshot, uint height)
    {
        // PolicyContract.Prefix_Hardfork
        snapshot.Add(StorageKey.Create(NativeContract.Policy.Id, 25, "Iara"u8.ToArray()), new StorageItem(height));
    }

    /// <summary>The m-of-n script every node derives for the validators of the chain.</summary>
    private static byte[] ExpectedScript(ConsensusContext context)
    {
        return Contract.CreateMultiSigRedeemScript(context.M, context.Validators);
    }

    /// <summary>Verifies <paramref name="block"/> the way a node receiving it does.</summary>
    private static bool IsAccepted(Block block, ConsensusContext context)
    {
        return block.Verify(s_protocol, context.Snapshot);
    }

    [TestMethod]
    public void EpochStart_NextConsensusAndTheNextValidators_ReadTheSameState()
    {
        // The bytes a candidate is stored as, the way StorageItem stores an interoperable object.
        static byte[] Candidate(bool registered, BigInteger votes)
            => BinarySerializer.Serialize(new Struct { registered, votes }, ExecutionEngineLimits.Default);

        // A committee of one: every block starts an epoch, so block 1 is produced the way the first
        // block of an epoch is, its NextConsensus computed from the votes instead of the cache.
        KeyPair standby = s_keys[0];
        ECPoint leadingBefore = s_keys[1].PublicKey, leadingAfter = s_keys[2].PublicKey;
        ProtocolSettings protocol = MockProtocolSettings.Default with { StandbyCommittee = [standby.PublicKey], ValidatorsCount = 1 };
        using var chain = new NeoSystem(protocol, new MockMemoryStoreProvider(new MemoryStore()));

        // An election is under way: two candidates, enough turnout for the votes to count, and the
        // first one leading.
        using (var snapshot = chain.GetSnapshotCache())
        {
            snapshot.Add(StorageKey.Create(NativeContract.NEO.Id, 1 /* NeoToken.Prefix_VotersCount */), new StorageItem(60_000_000));
            snapshot.Add(StorageKey.Create(NativeContract.NEO.Id, 33 /* NeoToken.Prefix_Candidate */, leadingBefore.ToArray()),
                new StorageItem(Candidate(true, 1)));
            snapshot.Commit();
        }

        using ConsensusContext context = new(chain, CreateSettings(), new KeySetSigner([standby]));
        context.Reset(0);
        Assert.AreEqual(1u, context.Block.Index);
        Assert.IsTrue(NeoToken.ShouldRefreshCommittee(context.Block.Index, protocol.CommitteeMembersCount));
        Assert.AreEqual(leadingBefore, NativeContract.NEO.ComputeNextBlockValidators(context.Snapshot, protocol)[0]);
        UInt160 nextConsensus = Contract.GetBFTAddress(NativeContract.NEO.ComputeNextBlockValidators(context.Snapshot, protocol));
        Assert.AreSequenceEqual(nextConsensus.ToArray(), context.Block.NextConsensus);

        // Block 1 is persisted. The ledger runs the native OnPersist before the transactions of the
        // block, and that is where the committee cache is refreshed. The same call is made here, on
        // the state the block starts from.
        using (var snapshot = chain.GetSnapshotCache())
        {
            // The template of block 1 completed the way CreateBlock completes it, without transactions.
            Header template = context.Block.Header;
            Block persisted = new()
            {
                Header = new Header
                {
                    Version = template.Version,
                    PrevHash = template.PrevHash,
                    MerkleRoot = MerkleTree.ComputeRoot([]),
                    Timestamp = template.Timestamp,
                    Index = template.Index,
                    PrimaryIndex = template.PrimaryIndex,
                    NextConsensus = template.NextConsensus,
                    Witness = Witness.Empty
                },
                Transactions = []
            };
            using (var engine = ApplicationEngine.Create(TriggerType.OnPersist, null, snapshot, persisted, protocol, 0))
            {
                using ScriptBuilder sb = new();
                sb.EmitSysCall(ApplicationEngine.System_Contract_NativeOnPersist);
                engine.LoadScript(sb.ToArray());
                VMState state = engine.Execute();
                Assert.AreEqual(VMState.HALT, state, engine.FaultException?.ToString());
            }

            // A transaction of block 1 turns the election around: counted by votes, the other
            // candidate leads now.
            snapshot.GetAndChange(StorageKey.Create(NativeContract.NEO.Id, 33 /* NeoToken.Prefix_Candidate */, leadingBefore.ToArray()))!.Value =
                Candidate(true, 0);
            snapshot.Add(StorageKey.Create(NativeContract.NEO.Id, 33 /* NeoToken.Prefix_Candidate */, leadingAfter.ToArray()),
                new StorageItem(Candidate(true, 9)));
            Assert.AreEqual(leadingAfter, NativeContract.NEO.ComputeNextBlockValidators(snapshot, protocol)[0]);

            // The validators of block 2 come from the cache, which was refreshed before that
            // transaction: they are the set that block 1 named in its NextConsensus. Had the cache
            // been refreshed after the transactions, the two would differ and no honestly produced
            // block 2 could be verified.
            ECPoint[] validators = NativeContract.NEO.GetNextBlockValidators(snapshot, protocol.ValidatorsCount);
            Assert.AreEqual(leadingBefore, validators[0]);
            Assert.AreEqual(nextConsensus, Contract.GetBFTAddress(validators));
            int m = validators.Length - (validators.Length - 1) / 3;
            Assert.AreEqual(nextConsensus, Contract.CreateMultiSigContract(m, validators).ScriptHash);
        }
    }

    [TestMethod]
    public void Reset_BeforeActivation_RecordTheScriptHashOfVersion0()
    {
        using ConsensusContext context = CreateContext();

        Assert.AreEqual(0u, context.Block.Header.Version);
        Assert.AreSequenceEqual(Contract.GetBFTAddress(context.Validators).ToArray(), context.Block.NextConsensus);
        Assert.IsFalse(context.LeavesVerificationScriptOut);
    }

    [TestMethod]
    public void Reset_ActivationAboveTheBlock_RecordTheScriptHashOfVersion0()
    {
        // Scheduled, but for the block after this one.
        using ConsensusContext context = CreateContext(iaraAt: 2);

        Assert.AreEqual(0u, context.Block.Header.Version);
        Assert.AreSequenceEqual(Contract.GetBFTAddress(context.Validators).ToArray(), context.Block.NextConsensus);
        Assert.IsFalse(context.LeavesVerificationScriptOut);
    }

    [TestMethod]
    public void Reset_AtActivation_RecordTheScriptAndKeepItInTheWitness()
    {
        using ConsensusContext context = CreateContext(iaraAt: 1);

        // The first header of version 1 records the script: the header before it, the genesis block,
        // records a script hash only. And as the chain has no script for its witness yet, the witness
        // carries the script.
        Assert.AreEqual(1u, context.Block.Header.Version);
        Assert.AreSequenceEqual(ExpectedScript(context), context.Block.NextConsensus);
        Assert.AreEqual(StateRootProvider.Root, context.Block.Header.PrevStateRoot);
        Assert.IsTrue(context.HasPrevStateRoot);
        Assert.IsFalse(context.LeavesVerificationScriptOut);

        Block block = context.CreateBlock();

        Assert.AreSequenceEqual(ExpectedScript(context), block.Header.Witness.VerificationScript.ToArray());
        Assert.IsTrue(IsAccepted(block, context));
    }

    /// <summary>
    /// A node that does not compute the state root can neither propose nor sign a block of version 1,
    /// as its header records the root: the node stays out of the round instead.
    /// </summary>
    [TestMethod]
    public void Reset_AtActivation_WithoutTheStateRoot_NeitherProposesNorSigns()
    {
        using var chain = new NeoSystem(s_protocol, new MockMemoryStoreProvider(new MemoryStore()));
        using (var snapshot = chain.GetSnapshotCache())
        {
            ActivateIara(snapshot, 1);
            snapshot.Commit();
        }

        using ConsensusContext context = new(chain, CreateSettings(), new KeySetSigner(s_keys));
        context.Reset(0);

        Assert.AreEqual(1u, context.Block.Header.Version);
        Assert.IsNull(context.Block.Header.PrevStateRoot);
        Assert.IsFalse(context.HasPrevStateRoot);
        Assert.IsNull(context.MakePrepareRequest());
        context.TransactionHashes = [];
        context.Transactions = new Dictionary<UInt256, Transaction>();
        Assert.IsNull(context.MakeCommit());
    }

    [TestMethod]
    public void CreateBlock_BeforeActivation_CarriesTheVerificationScript()
    {
        using ConsensusContext context = CreateContext();

        Block block = context.CreateBlock();

        Assert.AreEqual(0u, block.Version);
        Assert.AreSequenceEqual(ExpectedScript(context), block.Header.Witness.VerificationScript.ToArray());
        Assert.IsTrue(IsAccepted(block, context));
    }

    /// <summary>
    /// The consensus context is saved and loaded for a recovery from one block to the next. Whatever
    /// the version of the block, the next consensus has to survive that.
    /// </summary>
    [TestMethod]
    public void SerializeDeserialize_KeepsTheNextConsensusOfBothVersions()
    {
        foreach (uint version in new[] { 0u, 1u })
        {
            using ConsensusContext context = CreateContext(iaraAt: version > 0 ? 1u : uint.MaxValue);
            Assert.AreEqual(version, context.Block.Header.Version);

            using ConsensusContext loaded = new(neoSystem, CreateSettings(), new KeySetSigner(s_keys));
            MemoryReader reader = new(context.ToArray());
            loaded.Deserialize(ref reader);

            Assert.AreEqual(version, loaded.Block.Header.Version);
            Assert.AreSequenceEqual(context.Block.NextConsensus, loaded.Block.NextConsensus);
            Assert.AreEqual(context.Block.Header.PrevStateRoot, loaded.Block.Header.PrevStateRoot);
            Assert.AreEqual(context.Block.Header.PrimaryIndex, loaded.Block.Header.PrimaryIndex);
        }
    }

    /// <summary>
    /// Whatever the state of the chain, the producer never sends a block its own node would reject:
    /// the block is verified the way a node that receives it verifies it, after travelling over the wire.
    /// </summary>
    [TestMethod]
    public void CreateBlock_NeverSendsAFormItsOwnNodeWouldReject()
    {
        // Unscheduled, scheduled for this block, and scheduled for the next one.
        foreach (uint iaraAt in new[] { uint.MaxValue, 1u, 2u })
        {
            using ConsensusContext context = CreateContext(iaraAt);

            Block block = context.CreateBlock();

            MemoryReader reader = new(block.ToArray());
            Block received = reader.ReadSerializable<Block>();
            Assert.AreEqual(block.Hash, received.Hash);
            Assert.IsTrue(IsAccepted(received, context), $"Iara at {iaraAt}, block of version {block.Version}");
        }
    }

    /// <summary>
    /// A signer holding every key of the test chain.
    /// </summary>
    private sealed class KeySetSigner(KeyPair[] keys) : ISigner
    {
        public bool ContainsSignable(ECPoint publicKey) => keys.Any(k => k.PublicKey.Equals(publicKey));

        public ReadOnlyMemory<byte> SignBlock(Block block, ECPoint publicKey, uint network) => throw new NotSupportedException();

        public Witness SignExtensiblePayload(ExtensiblePayload payload, DataCache snapshot, uint network) => throw new NotSupportedException();
    }
}
