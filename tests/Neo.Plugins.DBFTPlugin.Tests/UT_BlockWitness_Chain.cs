// Copyright (C) 2015-2026 The Neo Project.
//
// UT_BlockWitness_Chain.cs file belongs to the neo project and is free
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
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.DBFTPlugin.Consensus;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using System.Security.Cryptography;
using ECPoint = Neo.Cryptography.ECC.ECPoint;

namespace Neo.Plugins.DBFTPlugin.Tests;

/// <summary>
/// A chain that is really produced: one node that is the only validator, the consensus service and the
/// ledger of the Neo library, nothing mocked in between. It covers the way from a commit to a persisted
/// block across the height the <c>Iara</c> hardfork is activated on.
/// </summary>
[TestClass]
public class UT_BlockWitness_Chain : TestKit
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    /// <summary>Signs with one key for real, the way a wallet does for the node it belongs to.</summary>
    private sealed class NodeSigner(KeyPair key) : ISigner
    {
        public bool ContainsSignable(ECPoint publicKey) => key.PublicKey.Equals(publicKey);

        public ReadOnlyMemory<byte> SignBlock(Block block, ECPoint publicKey, uint network) => block.Sign(key, network);

        public Witness SignExtensiblePayload(ExtensiblePayload payload, DataCache snapshot, uint network)
        {
            using ScriptBuilder sb = new();
            sb.EmitPush(payload.Sign(key, network));
            return new Witness
            {
                InvocationScript = sb.ToArray(),
                VerificationScript = Contract.CreateSignatureRedeemScript(key.PublicKey)
            };
        }
    }

    [TestMethod]
    public void Chain_LeavesTheScriptOutFromTheActivationHeight()
    {
        HeaderVersion1.Require();
        KeyPair validator = new(SHA256.HashData([(byte)77]));
        ProtocolSettings protocol = MockProtocolSettings.Default with
        {
            StandbyCommittee = [validator.PublicKey],
            ValidatorsCount = 1,
            MillisecondsPerBlock = 1000
        };
        using var chain = new NeoSystem(protocol, new MockMemoryStoreProvider(new MemoryStore()));
        chain.Blockchain.Ask(new Blockchain.Initialize()).ConfigureAwait(false).GetAwaiter().GetResult();

        const uint Activation = 4, Target = 7;
        // The committee has scheduled the hardfork before the first block, the way it does on chain.
        using (var snapshot = chain.GetSnapshotCache())
        {
            // PolicyContract.Prefix_Hardfork
            snapshot.Add(StorageKey.Create(NativeContract.Policy.Id, 25, "Iara"u8.ToArray()), new StorageItem(Activation));
            snapshot.Commit();
        }

        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["PluginConfiguration:IgnoreRecoveryLogs"] = "true"
        }).Build();
        // The service has to live in the system of the chain: it tells the ledger, the local node and
        // subscribes to the PersistCompleted the ledger publishes there. In the system of the test kit every
        // one of these would be a dead letter and no block would ever be persisted.
        IActorRef consensus = chain.ActorSystem.ActorOf(
            ConsensusService.Props(chain, new DbftSettings(config.GetSection("PluginConfiguration")), new NodeSigner(validator)), "consensus");

        consensus.Tell(new ConsensusService.Start());
        AwaitAssert(
            () => Assert.IsTrue(NativeContract.Ledger.CurrentIndex(chain.StoreView) >= Target, $"height {NativeContract.Ledger.CurrentIndex(chain.StoreView)}"),
            Timeout, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        chain.ActorSystem.Stop(consensus);

        // Every block is persisted in sequence. Before the activation height the blocks are of version 0
        // and carry the script in their witness. From the activation height on they are of version 1: the
        // first one carries the script, as the block before it is of version 0, and the ones after it
        // leave it out, as the consensus nodes are the ones of the block before them: the node takes the
        // script from the last block that carried it.
        using (var snapshot = chain.GetSnapshotCache())
        {
            UInt256 hash = NativeContract.Ledger.CurrentHash(snapshot);
            uint height = NativeContract.Ledger.CurrentIndex(snapshot);
            byte[] script = Contract.CreateMultiSigContract(1, [validator.PublicKey]).Script;
            UInt160 nextConsensus = Contract.GetBFTAddress([validator.PublicKey]);
            for (uint index = height; index >= 1; index--)
            {
                Block block = NativeContract.Ledger.GetBlock(snapshot, hash);
                Assert.AreEqual(index, block.Index);
                bool activated = PolicyContract.IsHardforkEnabled(protocol, snapshot, Hardfork.HF_Iara, index);
                Assert.AreEqual(index >= Activation, activated, $"rule at {index}");
                Assert.AreEqual(activated ? 1u : 0u, block.Header.Version, $"version at {index}");
                Assert.AreEqual(nextConsensus, block.NextConsensus, $"block {index}");

                if (index > Activation)
                    Assert.IsTrue(block.Header.Witness.VerificationScript.IsEmpty, $"block {index}");
                else
                    Assert.AreSequenceEqual(script, block.Header.Witness.VerificationScript.ToArray(), $"block {index}");

                // Every block of the chain is verified the way a node verifies the block it receives.
                Assert.IsTrue(block.Verify(protocol, snapshot), $"block {index}");
                hash = block.PrevHash;
            }
            Assert.AreEqual(NativeContract.Ledger.GetBlock(snapshot, 0).Hash, hash);
            Assert.IsTrue(height >= Target, $"the chain reached {height}");

            // The block is accepted in the form it was produced in only: the same block with the script
            // put back is not accepted, as the consensus nodes are the ones of the block before it.
            Block last = NativeContract.Ledger.GetBlock(snapshot, NativeContract.Ledger.CurrentHash(snapshot));
            Header header = last.Header.Clone();
            header.Witness = new Witness
            {
                InvocationScript = last.Header.Witness.InvocationScript,
                VerificationScript = script
            };
            Block carrying = new() { Header = header, Transactions = last.Transactions };
            Assert.AreEqual(last.Hash, carrying.Hash);
            Assert.IsFalse(carrying.Verify(protocol, snapshot));
        }

        using ConsensusContext next = new(chain, new DbftSettings(config.GetSection("PluginConfiguration")), new NodeSigner(validator));
        next.Reset(0);
        Assert.AreEqual(Contract.GetBFTAddress([validator.PublicKey]), next.Block.NextConsensus);
        Assert.IsFalse(next.ValidatorsChanged);
    }
}
