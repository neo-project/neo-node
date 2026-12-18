// Copyright (C) 2015-2026 The Neo Project.
//
// UT_BlockWitness.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Akka.Actor;
using Akka.TestKit.MsTest;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.IO;
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.DBFTPlugin.Consensus;
using Neo.Plugins.DBFTPlugin.Messages;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using System.Security.Cryptography;
using ECPoint = Neo.Cryptography.ECC.ECPoint;

#nullable enable annotations

namespace Neo.Plugins.DBFTPlugin.Tests;

/// <summary>
/// Covers the producing side of the witness rule the <c>Iara</c> hardfork introduces: from the height it
/// is activated on, blocks are of version 1, whose witness leaves its verification script out when the
/// consensus nodes of the block are the ones of the block before it, and carries it when they are not or
/// when the block before it is of version 0. Before that, blocks are of version 0 and always carry it.
/// </summary>
[TestClass]
public class UT_BlockWitness : TestKit
{
    private const int ValidatorCount = 4;

    /// <summary>The validators of the chain. Their keys are known here, so blocks are signed for real.</summary>
    private static readonly KeyPair[] s_keys = Enumerable.Range(1, ValidatorCount)
        .Select(i => new KeyPair(SHA256.HashData([(byte)i])))
        .ToArray();

    private static readonly ProtocolSettings s_protocol = MockProtocolSettings.Default with
    {
        // Listed the way the committee of the chain is: the next consensus of the genesis block is the
        // one of the validators in this order, so it stays the same as long as the validators do.
        StandbyCommittee = s_keys.Select(k => k.PublicKey).OrderBy(p => p).ToArray(),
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
    /// Records in the state of the chain that the <c>Iara</c> hardfork starts at <paramref name="height"/>,
    /// the way the committee schedules a hardfork on chain. <see cref="uint.MaxValue"/> leaves it unscheduled.
    /// </summary>
    private void ActivateIara(uint height)
    {
        if (height == uint.MaxValue) return;
        using var snapshot = neoSystem.GetSnapshotCache();
        // PolicyContract.Prefix_Hardfork
        snapshot.GetAndChange(StorageKey.Create(NativeContract.Policy.Id, 25, "Iara"u8.ToArray()), () => new StorageItem())
            .Set(height);
        snapshot.Commit();
    }

    /// <summary>
    /// A consensus context for the block after the current one, holding the commit payloads of every
    /// validator for view 0: everything <see cref="ConsensusContext.CreateBlock"/> needs.
    /// </summary>
    private ConsensusContext CreateContext()
    {
        ConsensusContext context = new(neoSystem, CreateSettings(), new KeySetSigner(s_keys));
        context.Reset(0);
        Assert.AreEqual(NativeContract.Ledger.CurrentIndex(context.Snapshot) + 1, context.Block.Index);
        Assert.AreEqual(ValidatorCount, context.Validators.Length);
        // Set the way the primary sets it when it fills the block.
        context.Block.Header.Timestamp = context.PrevHeader.Timestamp + (ulong)context.TimePerBlock.TotalMilliseconds;

        context.TransactionHashes = [];
        context.Transactions = new Dictionary<UInt256, Transaction>();
        Assert.IsNotNull(context.EnsureHeader());
        for (int i = 0; i < ValidatorCount; i++)
        {
            // Signed by the key of this validator; the validators are listed in the order of their
            // public keys, which is not the order the keys were created in.
            KeyPair key = s_keys.First(k => k.PublicKey.Equals(context.Validators[i]));
            ExtensiblePayload payload = context.CreatePayload(new Commit
            {
                BlockIndex = context.Block.Index,
                ValidatorIndex = (byte)i,
                ViewNumber = 0,
                Signature = context.Block.Sign(key, s_protocol.Network)
            });
            // The payload itself is signed as well, the way the node of the validator does it.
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
    /// Persists <paramref name="blocks"/> the way the ledger does, without verifying them: the chain is
    /// built the way the tests need it.
    /// </summary>
    private void Persist(params Block[] blocks)
    {
        neoSystem.Blockchain.Ask(new Blockchain.Import(blocks, Verify: false))
            .ConfigureAwait(false).GetAwaiter().GetResult();
    }

    /// <summary>
    /// A block that the consensus did not produce, for the chains the tests need. Only the fields of its
    /// header are read afterwards, never its witness.
    /// </summary>
    private static Block CraftBlock(uint index, UInt256 prevHash, ulong timestamp, UInt160 nextConsensus, uint version = 0)
    {
        return new Block
        {
            Header = new Header
            {
                Version = version,
                PrevHash = prevHash,
                MerkleRoot = MerkleTree.ComputeRoot(System.Array.Empty<UInt256>()),
                Timestamp = timestamp,
                Nonce = 0,
                Index = index,
                PrimaryIndex = 0,
                NextConsensus = nextConsensus,
                Witness = new Witness
                {
                    InvocationScript = ReadOnlyMemory<byte>.Empty,
                    VerificationScript = ReadOnlyMemory<byte>.Empty
                }
            },
            Transactions = []
        };
    }

    /// <summary>The same block with another verification script in its witness: its hash does not change.</summary>
    private static Block WithVerificationScript(Block block, byte[] script)
    {
        Header header = block.Header.Clone();
        header.Witness = new Witness
        {
            InvocationScript = block.Header.Witness.InvocationScript,
            VerificationScript = script
        };
        return new Block { Header = header, Transactions = block.Transactions };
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
    public void CreateBlock_BeforeActivation_CarriesTheVerificationScript()
    {
        // The first block carries the script, as there is nothing to compare its consensus nodes with.
        ActivateIara(uint.MaxValue);
        using (ConsensusContext first = CreateContext())
        {
            Persist(first.CreateBlock());
        }

        // Unscheduled, and scheduled for the block after the next one.
        foreach (uint iaraAt in new[] { uint.MaxValue, 3u })
        {
            ActivateIara(iaraAt);
            using ConsensusContext context = CreateContext();

            // The consensus nodes of this block are the ones of the block before it, but Iara is not
            // active at its height: the block is of version 0 and the witness carries the script.
            Assert.AreEqual(2u, context.Block.Index);
            Assert.AreEqual(0u, context.Block.Header.Version, $"Iara at {iaraAt}");

            Block block = context.CreateBlock();

            Assert.AreSequenceEqual(ExpectedScript(context), block.Header.Witness.VerificationScript.ToArray(), $"Iara at {iaraAt}");
            Assert.IsTrue(IsAccepted(block, context), $"Iara at {iaraAt}");
        }
    }

    [TestMethod]
    public void CreateBlock_FirstBlock_CarriesTheVerificationScript()
    {
        // The block before the first one is the genesis block, of version 0: the first version 1 block
        // carries the script, and so does every version 0 block.
        foreach (uint iaraAt in new[] { uint.MaxValue, 1u })
        {
            ActivateIara(iaraAt);
            using ConsensusContext context = CreateContext();

            Block block = context.CreateBlock();

            Assert.AreEqual(iaraAt == 1 ? 1u : 0u, block.Header.Version, $"Iara at {iaraAt}");
            Assert.AreSequenceEqual(ExpectedScript(context), block.Header.Witness.VerificationScript.ToArray());
            Assert.IsTrue(IsAccepted(block, context), $"Iara at {iaraAt}");
        }
    }

    [TestMethod]
    public void CreateBlock_SameConsensusAsTheBlockBefore_LeavesTheScriptOut()
    {
        HeaderVersion1.Require();
        ActivateIara(1);

        // The first version 1 block carries the script, as the block before it is of version 0.
        using (ConsensusContext first = CreateContext())
        {
            Block block = first.CreateBlock();
            Assert.AreEqual(1u, block.Header.Version);
            Assert.AreSequenceEqual(ExpectedScript(first), block.Header.Witness.VerificationScript.ToArray());
            Persist(block);
        }

        // The second one leaves it out: its consensus nodes are the ones of the block before it.
        using ConsensusContext context = CreateContext();
        Assert.AreEqual(2u, context.Block.Index);
        Assert.AreEqual(1u, context.Block.Header.Version);

        Block second = context.CreateBlock();

        Assert.IsTrue(second.Header.Witness.VerificationScript.IsEmpty);
        Assert.IsTrue(IsAccepted(second, context));

        // Carrying it anyway is not accepted: the node requires the script to be left out.
        Block carrying = WithVerificationScript(second, ExpectedScript(context));
        Assert.AreEqual(second.Hash, carrying.Hash);
        Assert.IsFalse(IsAccepted(carrying, context));
    }

    [TestMethod]
    public void CreateBlock_ConsensusChangedInTheBlockBefore_CarriesTheScript()
    {
        HeaderVersion1.Require();
        ActivateIara(1);

        UInt160 consensus;
        using (ConsensusContext probe = CreateContext())
        {
            consensus = probe.Block.NextConsensus;
        }

        // Two blocks the consensus did not produce: the first one carries the script of another set of
        // consensus nodes and names it, the second one names the ones of the state and carries no script.
        Header genesis;
        using (var snapshot = neoSystem.GetSnapshotCache())
        {
            genesis = NativeContract.Ledger.GetHeader(snapshot, 0u);
        }
        byte[] otherScript = Contract.CreateSignatureRedeemScript(s_keys[0].PublicKey);
        UInt160 other = otherScript.ToScriptHash();
        Block first = WithVerificationScript(CraftBlock(1, genesis.Hash, genesis.Timestamp + 1, other, version: 1), otherScript);
        Block second = CraftBlock(2, first.Hash, first.Timestamp + 1, consensus, version: 1);
        Persist(first, second);

        using ConsensusContext context = CreateContext();
        Assert.AreEqual(3u, context.Block.Index);
        Assert.AreEqual(1u, context.Block.Header.Version);
        // The headers of the chain carry the script of the first one, which is not the one this block needs.
        Assert.AreEqual(first.Hash, NativeContract.Ledger.GetLastHeaderWithScript(context.Snapshot)?.Hash);

        Block block = context.CreateBlock();

        // The consensus nodes of the block are not the ones of the block before it: the witness of the
        // block has to carry the script for them.
        Assert.AreSequenceEqual(ExpectedScript(context), block.Header.Witness.VerificationScript.ToArray());
        Assert.IsTrue(IsAccepted(block, context));

        // Leaving it out is not accepted.
        Assert.IsFalse(IsAccepted(WithVerificationScript(block, []), context));
    }

    /// <summary>
    /// The size the consensus expects of a block is the size of the block it produces: a version 1 block
    /// that leaves the verification script out is smaller, so a primary must not stop adding transactions
    /// early, and a backup must not reject a proposal that fits.
    /// </summary>
    [TestMethod]
    public void ExpectedBlockSize_IsTheSizeOfTheBlockProduced()
    {
        HeaderVersion1.Require();
        ActivateIara(1);

        // The first version 1 block carries the script.
        using (ConsensusContext first = CreateContext())
        {
            Block block = first.CreateBlock();
            Assert.IsFalse(block.Header.Witness.VerificationScript.IsEmpty);
            Assert.AreEqual(block.Size, first.GetExpectedBlockSize());
            Persist(block);
        }

        // The second one leaves it out: the size the consensus expects follows the form.
        using ConsensusContext context = CreateContext();
        Assert.AreEqual(2u, context.Block.Index);

        Block second = context.CreateBlock();
        Assert.IsTrue(second.Header.Witness.VerificationScript.IsEmpty);
        Assert.AreEqual(second.Size, context.GetExpectedBlockSize());
    }

    /// <summary>
    /// Whatever the state of the chain, the producer never sends a block its own node would reject:
    /// the block is verified the way a node that receives it verifies it, after travelling over the wire.
    /// </summary>
    [TestMethod]
    public void CreateBlock_NeverSendsABlockItsOwnNodeWouldReject()
    {
        HeaderVersion1.Require();
        // Unscheduled, scheduled for this block, and scheduled for the next one.
        foreach (uint iaraAt in new[] { uint.MaxValue, 1u, 2u })
        {
            ActivateIara(iaraAt);
            using ConsensusContext context = CreateContext();

            Block block = context.CreateBlock();

            MemoryReader reader = new(block.ToArray());
            Block received = reader.ReadSerializable<Block>();
            Assert.AreEqual(block.Hash, received.Hash);
            Assert.IsTrue(IsAccepted(received, context), $"Iara at {iaraAt}");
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

/// <summary>
/// Whether the <c>Neo</c> package the tests are built against knows header version 1. An older one refuses
/// to read a version 1 header, so the tests of the rule cannot run against it and are inconclusive.
/// </summary>
internal static class HeaderVersion1
{
    private static readonly bool s_supported = Probe();

    /// <summary>Makes the test inconclusive when the package has no header version 1 yet.</summary>
    public static void Require()
    {
        if (!s_supported) Assert.Inconclusive("The Neo package does not have header version 1 yet.");
    }

    private static bool Probe()
    {
        try
        {
            MemoryReader reader = new(new Block
            {
                Header = new Header
                {
                    Version = 1,
                    PrevHash = UInt256.Zero,
                    MerkleRoot = UInt256.Zero,
                    Timestamp = 1,
                    Index = 1,
                    PrimaryIndex = 0,
                    NextConsensus = UInt160.Zero,
                    Witness = new Witness
                    {
                        InvocationScript = ReadOnlyMemory<byte>.Empty,
                        VerificationScript = ReadOnlyMemory<byte>.Empty
                    }
                },
                Transactions = []
            }.ToArray());
            reader.ReadSerializable<Block>();
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
