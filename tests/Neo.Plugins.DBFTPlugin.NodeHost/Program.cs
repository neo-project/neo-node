// A node that is really run: the ledger, the local node with its TCP listener and, on the
// producing side, the consensus service of the DBFT plugin. Two of these are started as
// separate processes by the two-node test, so that the syncing one goes through a real TCP
// handshake and the real P2P messages of the node software.
//
// It prints one line per persisted block and exits once it has reached the height it was
// asked for, so that the test can read what the node really did.

using Akka.Actor;
using Microsoft.Extensions.Configuration;
using Neo.Builders;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.Ledger;
using Neo.Network.P2P;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.DBFTPlugin.Consensus;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using ECPoint = Neo.Cryptography.ECC.ECPoint;

namespace Neo.Plugins.DBFTPlugin.NodeHost;

internal static class Program
{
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

    private static uint s_seen;

    private static int Main(string[] args)
    {
        string role = Value(args, "--role") ?? "syncer";
        int port = int.Parse(Value(args, "--port") ?? "0");
        string? seed = Value(args, "--seed");
        uint target = uint.Parse(Value(args, "--target") ?? "10");
        int timeout = int.Parse(Value(args, "--timeout") ?? "120");
        uint delay = uint.Parse(Value(args, "--delay") ?? "4");

        // The same key on both sides: the committee and the only validator are this one key.
        KeyPair validator = new(SHA256.HashData([(byte)77]));
        ProtocolSettings protocol = ProtocolSettings.Default with
        {
            Network = 0x334F454E,
            StandbyCommittee = [validator.PublicKey],
            ValidatorsCount = 1,
            MillisecondsPerBlock = 500,
            SeedList = seed is null ? [] : [seed],
        };

        using NeoSystem system = new(protocol);
        Say($"GENESIS-SCHEDULED {Scheduled(system.StoreView)}");

        if (role == "producer")
        {
            // The committee schedules the hardfork the way it does on chain: with a transaction of
            // its own that calls Policy. Nothing is written into the state of the genesis block, so a
            // node that syncs later only learns the activation height from the block that carries it.
            system.Blockchain.Tell(ScheduleHardfork(system, protocol, validator, delay));
            // The switch is on by default, so the producing node sets nothing unless the caller asks
            // for the rollback form with --explicit-witness.
            Dictionary<string, string> plugin = new() { ["PluginConfiguration:IgnoreRecoveryLogs"] = "true" };
            if (args.Contains("--explicit-witness", StringComparer.Ordinal))
                plugin["PluginConfiguration:ImplicitBlockWitness"] = "false";
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(plugin).Build();
            IActorRef consensus = system.ActorSystem.ActorOf(
                ConsensusService.Props(system, new DbftSettings(config.GetSection("PluginConfiguration")), new NodeSigner(validator)),
                "consensus");
            consensus.Tell(new ConsensusService.Start());
        }

        system.StartNode(new ChannelsConfig
        {
            Tcp = new IPEndPoint(IPAddress.Loopback, port),
            MinDesiredConnections = 1,
            MaxConnections = 4,
            MaxConnectionsPerAddress = 3,
        });
        Say($"READY {role} {port}");

        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < timeout)
        {
            Report(system, protocol);
            uint height = NativeContract.Ledger.CurrentIndex(system.StoreView);
            if (height >= target)
            {
                Say($"DONE {height}");
                return 0;
            }
            Thread.Sleep(100);
        }

        Say($"TIMEOUT {NativeContract.Ledger.CurrentIndex(system.StoreView)}");
        return 2;
    }

    /// <summary>
    /// The transaction the committee sends to schedule <c>Iara</c>: it calls
    /// <c>activateHardfork</c> on the Policy contract and is signed by the committee address, which
    /// is the address all the NEO and GAS of the genesis block were minted to.
    /// </summary>
    private static Transaction ScheduleHardfork(NeoSystem system, ProtocolSettings protocol, KeyPair validator, uint delay)
    {
        UInt160 committee = NativeContract.NEO.GetCommitteeAddress(system.StoreView);
        uint current = NativeContract.Ledger.CurrentIndex(system.StoreView);

        byte[] script;
        using (ScriptBuilder sb = new())
            script = sb.EmitDynamicCall(NativeContract.Policy.Hash, "activateHardfork", "Iara", delay).ToArray();

        return TransactionBuilder.CreateEmpty()
            .Version(0)
            .Nonce(1)
            .SystemFee(1_00000000)
            .NetworkFee(1_00000000)
            .ValidUntil(current + 100)
            .AttachSystem(script)
            .AddSigner(committee, (signer, _) => signer.AddWitnessScope(WitnessScope.Global))
            .AddWitness((witness, tx) =>
            {
                witness.AddInvocation(sb => sb.EmitPush(tx.Sign(validator, protocol.Network)));
                witness.AddVerification(Contract.CreateMultiSigRedeemScript(1, [validator.PublicKey]));
            })
            .Build();
    }

    /// <summary>Prints every block that was persisted since the last look, oldest first.</summary>
    private static void Report(NeoSystem system, ProtocolSettings protocol)
    {
        using var snapshot = system.GetSnapshotCache();
        uint height = NativeContract.Ledger.CurrentIndex(snapshot);
        if (height <= s_seen) return;

        List<Block> blocks = [];
        UInt256 hash = NativeContract.Ledger.CurrentHash(snapshot);
        for (uint index = height; index > s_seen; index--)
        {
            Block block = NativeContract.Ledger.GetBlock(snapshot, hash)!;
            blocks.Add(block);
            hash = block.PrevHash;
        }
        blocks.Reverse();

        uint scheduled = Scheduled(snapshot);
        foreach (Block block in blocks)
        {
            bool scriptless = block.Header.Witness.VerificationScript.IsEmpty;
            bool active = PolicyContract.IsHardforkEnabled(protocol, snapshot, Hardfork.HF_Iara, block.Index);
            Say($"BLOCK {block.Index} {block.Hash} script={(scriptless ? 0 : 1)} iara={(active ? 1 : 0)} scheduled={scheduled}");
        }
        s_seen = height;
    }

    private static uint Scheduled(IReadOnlyStore snapshot) =>
        NativeContract.Policy.TryGetActivationHeightFromStorage(snapshot, Hardfork.HF_Iara, out uint height) ? height : 0;

    private static void Say(string line)
    {
        Console.WriteLine(line);
        Console.Out.Flush();
    }

    private static string? Value(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }
}
