// Copyright (C) 2015-2026 The Neo Project.
//
// UT_ImplicitBlockWitness.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Akka.TestKit.MsTest;
using Microsoft.Extensions.Configuration;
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
using System.Text.Json;
using ECPoint = Neo.Cryptography.ECC.ECPoint;

namespace Neo.Plugins.DBFTPlugin.Tests;

/// <summary>
/// Covers the producing side of the rule the <c>Iara</c> hardfork introduces: a block witness may
/// leave its verification script out, the node that receives the block taking the script from the
/// validator set kept by the NEO native contract. These cases need a Neo library that verifies such
/// a witness: the producer only sends a block without the script when its own node accepts it.
/// </summary>
[TestClass]
public class UT_ImplicitBlockWitness : TestKit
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
    }

    [TestCleanup]
    public void Cleanup()
    {
        neoSystem?.Dispose();
        Shutdown();
    }

    /// <summary>
    /// The plugin settings, with the recovery logs off so that no store is created on disk, and the
    /// local switch for the block witness set to <paramref name="implicitBlockWitness"/>.
    /// </summary>
    private static DbftSettings CreateSettings(bool implicitBlockWitness = true)
    {
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["PluginConfiguration:IgnoreRecoveryLogs"] = "true",
            ["PluginConfiguration:ImplicitBlockWitness"] = implicitBlockWitness ? "true" : "false"
        }).Build();
        return new DbftSettings(config.GetSection("PluginConfiguration"));
    }

    /// <summary>
    /// A consensus context for the block after genesis, holding the commit payloads of every
    /// validator for view 0: everything <see cref="ConsensusContext.CreateBlock"/> needs. The
    /// commits are returned, so that another context can be given the very same signatures.
    /// </summary>
    private (ConsensusContext Context, Commit[] Commits) CreateContext(DbftSettings settings)
    {
        RequireChainCoreLibrary();
        ConsensusContext context = new(neoSystem, settings, new KeySetSigner(s_keys));
        context.Reset(0);
        Assert.AreEqual(1u, context.Block.Index);
        Assert.AreEqual(ValidatorCount, context.Validators.Length);

        context.TransactionHashes = [];
        context.Transactions = new Dictionary<UInt256, Transaction>();
        Assert.IsNotNull(context.EnsureHeader());
        Commit[] commits = new Commit[ValidatorCount];
        for (int i = 0; i < ValidatorCount; i++)
        {
            commits[i] = new Commit
            {
                BlockIndex = context.Block.Index,
                ValidatorIndex = (byte)i,
                ViewNumber = 0,
                // Signed by the key of this validator; the validators are listed in the order of their
                // public keys, which is not the order the keys were created in.
                Signature = context.Block.Sign(s_keys.First(k => k.PublicKey.Equals(context.Validators[i])), s_protocol.Network)
            };
            context.CommitPayloads[i] = context.CreatePayload(commits[i]);
        }
        return (context, commits);
    }

    [TestMethod]
    public void EpochStart_NextConsensusAndTheNextValidators_ReadTheSameState()
    {
        RequireChainCoreLibrary();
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
        UInt160 nextConsensus = context.Block.NextConsensus;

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
            // transaction: they are the set that block 1 named in its NextConsensus, so block 2 is
            // accepted in both forms. Had the cache been refreshed after the transactions, the two
            // would differ and no honestly produced block 2 could be verified.
            ECPoint[] validators = NativeContract.NEO.GetNextBlockValidators(snapshot, protocol.ValidatorsCount);
            Assert.AreEqual(leadingBefore, validators[0]);
            Assert.AreEqual(nextConsensus, Contract.GetBFTAddress(validators), "the explicit form");
            // The script of the rule is reached through reflection, so that this file also compiles on a
            // Neo library that predates it; the guard above keeps the test from running there. It is an
            // instance method of the native contract, so the target is the NEO instance, not null.
            var getScript = typeof(NeoToken).GetMethod("GetNextBlockVerificationScript")!;
            byte[] script = (byte[])getScript.Invoke(NativeContract.NEO, [snapshot, (object)protocol.ValidatorsCount])!;
            Assert.AreEqual(nextConsensus, script.ToScriptHash(), "the implicit form");
        }
    }

    /// <summary>
    /// A consensus context for the block after genesis whose validators committed <paramref name="commits"/>.
    /// </summary>
    private ConsensusContext CreateContext(DbftSettings settings, Commit[] commits)
    {
        var (context, _) = CreateContext(settings);
        for (int i = 0; i < ValidatorCount; i++)
        {
            Assert.AreEqual(commits[i].BlockIndex, context.Block.Index);
            context.CommitPayloads[i] = context.CreatePayload(commits[i]);
        }
        return context;
    }

    /// <summary>
    /// Records in the state of the context that the <c>Iara</c> hardfork starts at <paramref name="height"/>,
    /// the way the committee schedules a hardfork on chain.
    /// </summary>
    private static void ActivateIara(ConsensusContext context, uint height)
    {
        // PolicyContract.Prefix_Hardfork
        context.Snapshot.Add(StorageKey.Create(NativeContract.Policy.Id, 25, "Iara"u8.ToArray()), new StorageItem(height));
    }

    /// <summary>The m-of-n script every node derives for the validators of the chain.</summary>
    private static byte[] ExpectedScript(ConsensusContext context)
    {
        return Contract.CreateMultiSigRedeemScript(context.M, context.Validators);
    }

    /// <summary>Verifies the witness of <paramref name="block"/> the way a node receiving it does.</summary>
    private static bool IsAccepted(Block block, ConsensusContext context)
    {
        return block.Header.VerifyWitnesses(s_protocol, context.Snapshot, BlockWitnessGas, capGas: false);
    }

    [TestMethod]
    public void CreateBlock_BeforeActivation_CarriesTheVerificationScript()
    {
        using ConsensusContext context = CreateContext(CreateSettings()).Context;

        Block block = context.CreateBlock();

        Assert.AreEqual(ExpectedScript(context).ToHexString(), block.Header.Witness.VerificationScript.Span.ToHexString());
        Assert.IsTrue(IsAccepted(block, context));
    }

    [TestMethod]
    public void UseImplicitBlockWitness_NeedsTheSwitchAndTheHardfork()
    {
        using ConsensusContext context = CreateContext(CreateSettings(implicitBlockWitness: false)).Context;
        Assert.IsFalse(context.UseImplicitBlockWitness);
        ActivateIara(context, context.Block.Index);
        Assert.IsFalse(context.UseImplicitBlockWitness, "switched off");

        using ConsensusContext scheduledLater = CreateContext(CreateSettings()).Context;
        Assert.IsFalse(scheduledLater.UseImplicitBlockWitness, "not active at this height");
        ActivateIara(scheduledLater, scheduledLater.Block.Index);
        Assert.IsTrue(scheduledLater.UseImplicitBlockWitness);
    }

    /// <summary>
    /// These cases run against the Neo library of the chain, which verifies a block witness without
    /// a script and derives the standby validators from the committee of their own record. An older
    /// library has neither: it rejects that witness, and a settings record derived with a
    /// <see langword="with"/> expression inherits the validators of the record it was derived from,
    /// so the genesis block it builds does not match the validators of the chain.
    /// </summary>
    private static void RequireChainCoreLibrary()
    {
        if (typeof(NeoToken).GetMethod("GetNextBlockVerificationScript") is null)
            Assert.Inconclusive("The Neo library this test runs on predates the rule for a block witness without a verification script.");
    }

    [TestMethod]
    public void CreateBlock_AfterActivation_LeavesTheVerificationScriptOut()
    {
        // Both forms are built from the very same commit signatures, so the two witnesses can be compared.
        (ConsensusContext signed, Commit[] commits) = CreateContext(CreateSettings());
        using ConsensusContext explicitContext = CreateContext(CreateSettings(implicitBlockWitness: false), commits);
        Block explicitBlock = explicitContext.CreateBlock();

        using ConsensusContext context = CreateContext(CreateSettings(), commits);
        ActivateIara(context, context.Block.Index);
        Block block = context.CreateBlock();
        signed.Dispose();

        // Only the script is gone: the signatures are the very same bytes, and the block is the same block.
        Assert.IsTrue(block.Header.Witness.VerificationScript.IsEmpty);
        Assert.AreEqual(explicitBlock.Header.Witness.InvocationScript.Span.ToHexString(), block.Header.Witness.InvocationScript.Span.ToHexString());
        Assert.AreEqual(explicitBlock.Hash, block.Hash);
        Assert.IsTrue(block.Size < explicitBlock.Size);

        // ... and it is the form this node accepts, also after travelling over the wire.
        Assert.IsTrue(IsAccepted(block, context));
        MemoryReader reader = new(block.ToArray());
        Block received = reader.ReadSerializable<Block>();
        Assert.AreEqual(block.Hash, received.Hash);
        Assert.IsTrue(received.Header.Witness.VerificationScript.IsEmpty);
        Assert.IsTrue(IsAccepted(received, context));
    }

    [TestMethod]
    public void CreateBlock_ActivationAboveTheBlock_CarriesTheVerificationScript()
    {
        using ConsensusContext context = CreateContext(CreateSettings()).Context;
        // Scheduled, but for the block after this one.
        ActivateIara(context, context.Block.Index + 1);

        Block block = context.CreateBlock();

        Assert.AreEqual(ExpectedScript(context).ToHexString(), block.Header.Witness.VerificationScript.Span.ToHexString());
    }

    [TestMethod]
    public void CreateBlock_SwitchedOff_CarriesTheVerificationScript()
    {
        using ConsensusContext context = CreateContext(CreateSettings(implicitBlockWitness: false)).Context;
        ActivateIara(context, context.Block.Index);

        Block block = context.CreateBlock();

        Assert.AreEqual(ExpectedScript(context).ToHexString(), block.Header.Witness.VerificationScript.Span.ToHexString());
        Assert.IsTrue(IsAccepted(block, context));
    }

    [TestMethod]
    public void CreateBlock_NotAcceptedWithoutTheScript_CarriesTheVerificationScript()
    {
        using ConsensusContext context = CreateContext(CreateSettings()).Context;
        ActivateIara(context, context.Block.Index);
        // The state holds no validator set, so the node can not build the script the witness would
        // be verified with. The block must not go out in a form this node itself rejects.
        context.Snapshot.Delete(StorageKey.Create(NativeContract.NEO.Id, 14 /* NeoToken.Prefix_Committee */));

        Block block = context.CreateBlock();

        Assert.AreEqual(ExpectedScript(context).ToHexString(), block.Header.Witness.VerificationScript.Span.ToHexString());
        Assert.IsTrue(IsAccepted(block, context));
    }

    /// <summary>
    /// The producer never sends a form its own node would reject: with the hardfork in force, a node
    /// whose library accepts a witness without a verification script leaves the script out, and one
    /// whose library does not accept it keeps the script. This is the one case of the rule that a
    /// library predating it can run, so it is not guarded and it holds on every library.
    /// </summary>
    [TestMethod]
    public void CreateBlock_NeverSendsAFormItsOwnNodeWouldReject()
    {
        // The settings are built from scratch rather than derived from a record another test may have
        // read already: an older library keeps the validators it computed once, so a derived record
        // would report the validators of the record it came from instead of the committee given here.
        ProtocolSettings protocol = new()
        {
            Network = MockProtocolSettings.Default.Network,
            AddressVersion = MockProtocolSettings.Default.AddressVersion,
            StandbyCommittee = s_keys.Select(k => k.PublicKey).ToArray(),
            ValidatorsCount = ValidatorCount,
            SeedList = [],
            MillisecondsPerBlock = MockProtocolSettings.Default.MillisecondsPerBlock,
            MaxTransactionsPerBlock = MockProtocolSettings.Default.MaxTransactionsPerBlock,
            MaxValidUntilBlockIncrement = MockProtocolSettings.Default.MaxValidUntilBlockIncrement,
            MemoryPoolMaxTransactions = MockProtocolSettings.Default.MemoryPoolMaxTransactions,
            MaxTraceableBlocks = MockProtocolSettings.Default.MaxTraceableBlocks,
            InitialGasDistribution = MockProtocolSettings.Default.InitialGasDistribution,
            Hardforks = MockProtocolSettings.Default.Hardforks,
        };
        using var chain = new NeoSystem(protocol, new MockMemoryStoreProvider(new MemoryStore()));
        using ConsensusContext context = new(chain, CreateSettings(), new KeySetSigner(s_keys));
        context.Reset(0);
        Assert.AreEqual(1u, context.Block.Index);
        Assert.AreEqual(ValidatorCount, context.Validators.Length);

        context.TransactionHashes = [];
        context.Transactions = new Dictionary<UInt256, Transaction>();
        Assert.IsNotNull(context.EnsureHeader());
        for (int i = 0; i < ValidatorCount; i++)
        {
            context.CommitPayloads[i] = context.CreatePayload(new Commit
            {
                BlockIndex = context.Block.Index,
                ValidatorIndex = (byte)i,
                ViewNumber = 0,
                Signature = context.Block.Sign(s_keys.First(k => k.PublicKey.Equals(context.Validators[i])), protocol.Network)
            });
        }

        ActivateIara(context, context.Block.Index);
        Assert.IsTrue(context.UseImplicitBlockWitness, "the hardfork is in force and the switch is on");

        Block block = context.CreateBlock();

        // Whatever form the block took, it is one this node accepts itself.
        Assert.IsTrue(block.Header.VerifyWitnesses(protocol, context.Snapshot, BlockWitnessGas, capGas: false));
        if (typeof(NeoToken).GetMethod("GetNextBlockVerificationScript") is null)
            Assert.AreEqual(ExpectedScript(context).ToHexString(), block.Header.Witness.VerificationScript.Span.ToHexString(), "a library without the rule keeps the script");
        else
            Assert.IsTrue(block.Header.Witness.VerificationScript.IsEmpty, "a library with the rule leaves the script out");
    }

    [TestMethod]
    public void Settings_ImplicitBlockWitness_IsOnByDefault()
    {
        // From the activation height on the blocks take the new form without an operator doing
        // anything, as with every hardfork. Only a node that verifies the rule sends such a block.
        Assert.IsTrue(new DbftSettings().ImplicitBlockWitness);
        Assert.IsTrue(CreateSettings(implicitBlockWitness: true).ImplicitBlockWitness);
        Assert.IsFalse(CreateSettings(implicitBlockWitness: false).ImplicitBlockWitness);

        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["PluginConfiguration:IgnoreRecoveryLogs"] = "true" })
            .Build();
        Assert.IsTrue(new DbftSettings(config.GetSection("PluginConfiguration")).ImplicitBlockWitness, "the key is absent");
    }

    [TestMethod]
    public void Settings_ShippedConfiguration_TurnsImplicitBlockWitnessOn()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "neo-node.sln")))
            dir = dir.Parent;
        Assert.IsNotNull(dir, "the root of the repository was not found");

        using JsonDocument shipped = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "plugins", "DBFTPlugin", "DBFTPlugin.json")));
        Assert.IsTrue(shipped.RootElement.GetProperty("PluginConfiguration").TryGetProperty("ImplicitBlockWitness", out JsonElement value),
            "the shipped configuration does not set ImplicitBlockWitness");
        Assert.AreEqual(JsonValueKind.True, value.ValueKind, "the shipped configuration turns the switch off");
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
