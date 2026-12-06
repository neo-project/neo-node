// A node that is really run: the ledger, the local node with its TCP listener and, on the
// producing side, the consensus service of the DBFT plugin. Several of these are started as
// separate processes by the multi-node tests, so that the syncing ones go through a real TCP
// handshake and the real P2P messages of the node software.
//
// It prints one line per persisted block, one line whenever the set of its peers changes, and
// exits once it has reached the height it was asked for, so that the test can read what the node
// really did.
//
// Roles:
//   producer  schedules the hardfork with a committee transaction and produces the chain.
//             With --election the committee has two seats and the producer registers both keys
//             as candidates and votes, so that the validator changes at an epoch boundary.
//   syncer    starts from the genesis block and syncs from --seed.
//   liar      syncs from --seed like a syncer, then answers P2P requests itself on --serve,
//             from its own copy of the chain. It is a peer of the node under attack, speaking
//             the node protocol over a socket it owns, so that it can hand out a block header
//             that no honest node would send (--attack outsider|replay at --attack-height).

using Akka.Actor;
using Microsoft.Extensions.Configuration;
using Neo.Builders;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.IO;
using Neo.Ledger;
using Neo.Network.P2P;
using Neo.Network.P2P.Capabilities;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.DBFTPlugin.Consensus;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.Wallets;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using ECPoint = Neo.Cryptography.ECC.ECPoint;

namespace Neo.Plugins.DBFTPlugin.NodeHost;

internal static class Program
{
    /// <summary>Signs for real with the keys it holds, the way a wallet does for the node it belongs to.</summary>
    private sealed class NodeSigner(IReadOnlyList<KeyPair> keys) : ISigner
    {
        public bool ContainsSignable(ECPoint publicKey) => keys.Any(k => k.PublicKey.Equals(publicKey));

        public ReadOnlyMemory<byte> SignBlock(Block block, ECPoint publicKey, uint network) =>
            block.Sign(keys.First(k => k.PublicKey.Equals(publicKey)), network);

        public Witness SignExtensiblePayload(ExtensiblePayload payload, DataCache snapshot, uint network)
        {
            KeyPair key = keys[0];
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
        int? serve = args.Contains("--serve", StringComparer.Ordinal) ? int.Parse(Value(args, "--serve")!) : null;
        string attack = Value(args, "--attack") ?? "none";
        uint attackHeight = uint.Parse(Value(args, "--attack-height") ?? target.ToString());
        bool election = args.Contains("--election", StringComparer.Ordinal);

        // The same keys on both sides. Without --election the committee and the only validator are
        // the first key. With it the committee has two seats, the first key starts as the only
        // validator, and the producer moves the validator seat to the second key by voting.
        KeyPair first = new(SHA256.HashData([(byte)77]));
        KeyPair second = new(SHA256.HashData([(byte)78]));
        KeyPair[] committee = election ? [first, second] : [first];
        ProtocolSettings protocol = ProtocolSettings.Default with
        {
            Network = 0x334F454E,
            StandbyCommittee = committee.Select(k => k.PublicKey).ToArray(),
            ValidatorsCount = 1,
            MillisecondsPerBlock = 500,
            // The liar pulls the heights it was asked to hold itself. Left with the producer as a
            // seed, its node would sync the way a syncer does and keep whatever the producer had
            // reached when it connected, which is more than the height it was asked to hold.
            SeedList = seed is null || role == "liar" ? [] : [seed],
        };

        using NeoSystem system = new(protocol);
        Say($"GENESIS-SCHEDULED {Scheduled(system.StoreView)}");

        if (role == "producer")
        {
            // The committee schedules the hardfork the way it does on chain: with a transaction of
            // its own that calls Policy. Nothing is written into the state of the genesis block, so a
            // node that syncs later only learns the activation height from the block that carries it.
            system.Blockchain.Tell(ScheduleHardfork(protocol, committee,
                NativeContract.Ledger.CurrentIndex(system.StoreView), delay));
            if (election)
                foreach (Transaction transaction in RegisterCandidates(protocol, committee, first, second))
                    system.Blockchain.Tell(transaction);
            // The switch is on by default, so the producing node sets nothing unless the caller asks
            // for the rollback form with --explicit-witness.
            Dictionary<string, string> plugin = new() { ["PluginConfiguration:IgnoreRecoveryLogs"] = "true" };
            // Registering a candidate costs a thousand GAS, and a block may spend twenty by default:
            // without this the two registrations are never put into a block and no election is held.
            if (election) plugin["PluginConfiguration:MaxBlockSystemFee"] = "1000000000000";
            if (args.Contains("--explicit-witness", StringComparer.Ordinal))
                plugin["PluginConfiguration:ImplicitBlockWitness"] = "false";
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(plugin).Build();
            IActorRef consensus = system.ActorSystem.ActorOf(
                ConsensusService.Props(system, new DbftSettings(config.GetSection("PluginConfiguration")), new NodeSigner([first, second])),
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

        if (role == "liar")
            Fetch(system, protocol, seed!, target);

        Stopwatch watch = Stopwatch.StartNew();
        bool voted = false;
        string peers = "";
        uint height = 0;
        while (watch.Elapsed.TotalSeconds < timeout)
        {
            // The height of the block that was reported: the loop goes by what was printed, so that a
            // block persisted between the report and the check below can not make the node say it is
            // done with a height it never printed.
            height = Report(system, protocol);

            string known = PeerPorts(system);
            if (known != peers)
            {
                peers = known;
                Say($"PEERS [{peers}]");
            }

            // The vote goes in after the candidates are registered, which is in the first block.
            if (role == "producer" && election && !voted && height >= 1)
            {
                system.Blockchain.Tell(Vote(protocol, committee, second, height));
                voted = true;
                Say("VOTED");
            }

            if (height >= target)
            {
                if (serve is int serving)
                {
                    Say($"SYNCED {height}");
                    Serve(system, protocol, serving, attack, attackHeight, new KeyPair(SHA256.HashData([(byte)99])),
                        TimeSpan.FromSeconds(timeout) - watch.Elapsed).GetAwaiter().GetResult();
                    return 0;
                }
                Say($"DONE {height}");
                return 0;
            }
            Thread.Sleep(100);
        }

        Say($"TIMEOUT {height}");
        return 2;
    }

    /// <summary>
    /// The transaction the committee sends to schedule <c>Iara</c>: it calls
    /// <c>activateHardfork</c> on the Policy contract and is signed by the committee address, which
    /// is the m-of-n account of the committee members.
    /// </summary>
    private static Transaction ScheduleHardfork(ProtocolSettings protocol, KeyPair[] committee, uint current, uint delay)
    {
        UInt160 address = Contract.CreateMultiSigRedeemScript(committee.Length - (committee.Length - 1) / 3,
            committee.Select(k => k.PublicKey).OrderBy(p => p).ToArray()).ToScriptHash();

        byte[] script;
        using (ScriptBuilder sb = new())
            script = sb.EmitDynamicCall(NativeContract.Policy.Hash, "activateHardfork", "Iara", delay).ToArray();

        TransactionBuilder builder = TransactionBuilder.CreateEmpty()
            .Version(0)
            .Nonce(1)
            .SystemFee(1_00000000)
            .NetworkFee(1_00000000)
            .ValidUntil(current + 100)
            .AttachSystem(script);

        // Policy asks only for the committee to witness the call, so the fee can be paid by whoever
        // holds the GAS. The genesis block pays the standby validators, and with fewer validators
        // than committee members that is an account of its own: the committee address holds nothing.
        UInt160 holder = Holder(protocol, committee);
        bool holderPays = holder != address;
        if (holderPays)
            builder.AddSigner(holder, (signer, _) => signer.AddWitnessScope(WitnessScope.Global));
        builder.AddSigner(address, (signer, _) => signer.AddWitnessScope(WitnessScope.Global));

        // The witnesses are made once every signer is in: a witness signs the whole transaction, the
        // signers and the fees included, so a signer added after it has signed leaves it behind and
        // the ledger takes the transaction for one with a signature that does not belong to it.
        Transaction transaction = builder.Build();
        transaction.Witnesses = holderPays
            ? [Of(transaction, Validators(protocol, committee), protocol.Network), Of(transaction, committee, protocol.Network)]
            : [Of(transaction, committee, protocol.Network)];
        return transaction;
    }

    /// <summary>The keys of the standby validators, which are the first of the committee.</summary>
    private static KeyPair[] Validators(ProtocolSettings protocol, KeyPair[] committee) =>
        [.. committee.Take(protocol.ValidatorsCount)];

    /// <summary>
    /// The account the genesis block pays: the BFT address of the standby validators. With one
    /// validator and a committee of two it is not the committee address, and it is the only account
    /// that holds NEO and GAS.
    /// </summary>
    private static UInt160 Holder(ProtocolSettings protocol, KeyPair[] committee) =>
        Contract.GetBFTAddress(Validators(protocol, committee).Select(k => k.PublicKey).ToArray());

    /// <summary>
    /// The m-of-n witness of the keys of a committee: the signatures in the order the public keys
    /// have in the verification script, which is the order the script checks them in.
    /// </summary>
    private static Witness Of(Transaction transaction, KeyPair[] keys, uint network)
    {
        KeyPair[] order = [.. keys.OrderBy(k => k.PublicKey, Comparer<ECPoint>.Default)];
        using ScriptBuilder sb = new();
        foreach (KeyPair key in order) sb.EmitPush(transaction.Sign(key, network));
        return new Witness
        {
            InvocationScript = sb.ToArray(),
            VerificationScript = Contract.CreateMultiSigRedeemScript(order.Length - (order.Length - 1) / 3, order.Select(k => k.PublicKey).ToArray()),
        };
    }

    /// <summary>The witness of a single key: its signature and the script that checks it.</summary>
    private static Witness Of(Transaction transaction, KeyPair key, uint network)
    {
        using ScriptBuilder sb = new();
        return new Witness
        {
            InvocationScript = sb.EmitPush(transaction.Sign(key, network)).ToArray(),
            VerificationScript = Contract.CreateSignatureRedeemScript(key.PublicKey),
        };
    }

    /// <summary>
    /// The transactions that register both committee members as candidates. Registering costs a
    /// thousand GAS, which only the account the genesis block paid holds; each candidate signs for
    /// its own registration, because a candidate has to consent to stand.
    /// </summary>
    private static IEnumerable<Transaction> RegisterCandidates(ProtocolSettings protocol, KeyPair[] committee, KeyPair payer, KeyPair other)
    {
        UInt160 holder = Holder(protocol, committee);
        UInt160 payerAccount = Contract.CreateSignatureRedeemScript(payer.PublicKey).ToScriptHash();
        UInt160 otherAccount = Contract.CreateSignatureRedeemScript(other.PublicKey).ToScriptHash();

        Transaction first = TransactionBuilder.CreateEmpty()
            .Version(0)
            .Nonce(2)
            .NetworkFee(1_00000000)
            .ValidUntil(100)
            .AttachSystem(sb => sb.EmitDynamicCall(NativeContract.NEO.Hash, "registerCandidate", payer.PublicKey.ToArray()))
            .AddSigner(holder, (signer, _) => signer.AddWitnessScope(WitnessScope.Global))
            .AddSigner(payerAccount, (signer, _) => signer.AddWitnessScope(WitnessScope.Global))
            .Build();

        Transaction second = TransactionBuilder.CreateEmpty()
            .Version(0)
            .Nonce(3)
            .NetworkFee(1_00000000)
            .ValidUntil(100)
            .AttachSystem(sb => sb.EmitDynamicCall(NativeContract.NEO.Hash, "registerCandidate", other.PublicKey.ToArray()))
            .AddSigner(holder, (signer, _) => signer.AddWitnessScope(WitnessScope.Global))
            .AddSigner(payerAccount, (signer, _) => signer.AddWitnessScope(WitnessScope.Global))
            .AddSigner(otherAccount, (signer, _) => signer.AddWitnessScope(WitnessScope.Global))
            .Build();

        // Registering a candidate costs 1000 GAS, more than the 32-bit system fee the builder takes.
        // The fee is part of what the witnesses sign, so it is set before they sign, not after.
        first.SystemFee = second.SystemFee = 1000_10000000L;
        first.Witnesses = [Of(first, Validators(protocol, committee), protocol.Network), Of(first, payer, protocol.Network)];
        second.Witnesses = [Of(second, Validators(protocol, committee), protocol.Network), Of(second, payer, protocol.Network), Of(second, other, protocol.Network)];
        yield return first;
        yield return second;
    }

    /// <summary>
    /// The transaction by which the holder of all the NEO votes for the second key. From the next
    /// election that key leads the committee, and with one validator it takes the validator seat.
    /// </summary>
    private static Transaction Vote(ProtocolSettings protocol, KeyPair[] committee, KeyPair candidate, uint current)
    {
        UInt160 holder = Holder(protocol, committee);
        Transaction transaction = TransactionBuilder.CreateEmpty()
            .Version(0)
            .Nonce(4)
            .SystemFee(1_00000000)
            .NetworkFee(1_00000000)
            .ValidUntil(current + 100)
            .AttachSystem(sb => sb.EmitDynamicCall(NativeContract.NEO.Hash, "vote", holder, candidate.PublicKey.ToArray()))
            .AddSigner(holder, (signer, _) => signer.AddWitnessScope(WitnessScope.Global))
            .Build();
        transaction.Witnesses = [Of(transaction, Validators(protocol, committee), protocol.Network)];
        return transaction;
    }

    /// <summary>Prints every block that was persisted since the last look, oldest first, and returns the height it read.</summary>
    private static uint Report(NeoSystem system, ProtocolSettings protocol)
    {
        using var snapshot = system.GetSnapshotCache();
        uint height = NativeContract.Ledger.CurrentIndex(snapshot);
        if (height <= s_seen) return height;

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
            Say($"BLOCK {block.Index} {block.Hash} script={(scriptless ? 0 : 1)} iara={(active ? 1 : 0)} scheduled={scheduled} next={block.NextConsensus}");
        }
        s_seen = height;
        return height;
    }

    private static uint Scheduled(IReadOnlyStore snapshot) =>
        NativeContract.Policy.TryGetActivationHeightFromStorage(snapshot, Hardfork.HF_Iara, out uint height) ? height : 0;

    private static LocalNode Instance(NeoSystem system) =>
        system.LocalNode.Ask<LocalNode>(new LocalNode.GetInstance()).GetAwaiter().GetResult();

    private static string PeerPorts(NeoSystem system) =>
        string.Join(",", Instance(system).GetRemoteNodes().Select(node => node.ListenerTcpPort).OrderBy(p => p));

    #region The liar as a peer

    /// <summary>
    /// Pulls the heights the liar was asked to hold from the producing node and persists them into
    /// its own ledger, asking for exactly what is still missing and stopping at the height it was given.
    /// </summary>
    /// <remarks>
    /// A node that syncs over the node protocol asks for a hundred blocks at once and takes every one
    /// of them the producer has, so it ends up holding whatever the producer had reached when it
    /// connected. That is more than the height the test means the liar to hold, and a liar that hands
    /// out blocks past the attacked height is not the peer the test describes.
    /// </remarks>
    private static void Fetch(NeoSystem system, ProtocolSettings protocol, string seed, uint height)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (NativeContract.Ledger.CurrentIndex(system.StoreView) < height && watch.Elapsed < TimeSpan.FromSeconds(90))
        {
            try { Pull(system, protocol, seed, height).GetAwaiter().GetResult(); }
            // The producer is not listening yet, or dropped the connection, or has not reached the
            // height yet: the request is made again on a new connection.
            catch (Exception) { }
            Thread.Sleep(200);
        }
    }

    /// <summary>One connection to the producing node: the handshake, then the blocks that are missing.</summary>
    private static async Task Pull(NeoSystem system, ProtocolSettings protocol, string seed, uint height)
    {
        using TcpClient client = new();
        await client.ConnectAsync(IPEndPoint.Parse(seed));
        NetworkStream stream = client.GetStream();
        SemaphoreSlim sending = new(1);

        async Task Send(MessageCommand command, ISerializable? payload)
        {
            byte[] bytes = Message.Create(command, payload).ToArray(false);
            await sending.WaitAsync();
            try { await stream.WriteAsync(bytes); }
            finally { sending.Release(); }
        }

        await Send(MessageCommand.Version, VersionPayload.Create(protocol.Network,
            (uint)Random.Shared.NextInt64(1L << 32), "/liar:1.0.0/", new FullNodeCapability(0)));

        uint next = NativeContract.Ledger.CurrentIndex(system.StoreView) + 1;
        uint asked = 0;
        bool handshaken = false;
        while (next <= height)
        {
            // The node software answers this request with the blocks themselves, up to the count asked
            // for, and with nothing at all when it does not have the height yet.
            if (handshaken && asked != next)
            {
                await Send(MessageCommand.GetBlockByIndex, GetBlockByIndexPayload.Create(next, (short)(height - next + 1)));
                asked = next;
            }

            // Nothing to read for five seconds means the producer has not got that far: give the
            // connection up and ask again rather than wait for the idle timeout of the node software.
            using CancellationTokenSource wait = new(TimeSpan.FromSeconds(5));
            (MessageCommand command, byte[] payload) = await ReadMessage(stream, wait.Token);
            switch (command)
            {
                case MessageCommand.Version:
                    await Send(MessageCommand.Verack, null);
                    break;
                case MessageCommand.Verack:
                    handshaken = true;
                    break;
                case MessageCommand.Ping when payload.Length >= 12:
                    await Send(MessageCommand.Pong, PingPayload.Create(0, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8))));
                    break;
                case MessageCommand.Block:
                    {
                        MemoryReader reader = new(payload);
                        Block block = reader.ReadSerializable<Block>();
                        if (block.Index != next) break;
                        // Wait for the verdict: the ledger has persisted the block by the time it answers.
                        Blockchain.RelayResult verdict = await system.Blockchain.Ask<Blockchain.RelayResult>(block);
                        if (verdict.Result != VerifyResult.Succeed)
                            throw new InvalidOperationException($"the block at {block.Index} was not taken: {verdict.Result}");
                        next = block.Index + 1;
                    }
                    break;
            }
        }
    }

    private const byte Compressed = (byte)MessageFlags.Compressed;

    /// <summary>Answers the node protocol on <paramref name="port"/> until the time runs out.</summary>
    private static async Task Serve(NeoSystem system, ProtocolSettings protocol, int port, string attack, uint attackHeight,
        KeyPair outsider, TimeSpan limit)
    {
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();
        Say($"SERVING {port} {attack} {attackHeight}");
        List<Task> peers = [];
        using CancellationTokenSource stop = new(limit);
        try
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                peers.Add(Task.Run(() => ServePeer(client, system, protocol, attack, attackHeight, outsider)));
            }
        }
        catch (OperationCanceledException) { }
        await Task.WhenAll(peers);
    }

    /// <summary>One connection from the node under attack: the handshake, then what it asks for.</summary>
    private static async Task ServePeer(TcpClient client, NeoSystem system, ProtocolSettings protocol, string attack, uint attackHeight, KeyPair outsider)
    {
        using TcpClient _ = client;
        NetworkStream stream = client.GetStream();
        stream.ReadTimeout = 30_000;
        SemaphoreSlim sending = new(1);
        bool announced = false;
        bool handshaken = false;

        async Task Send(MessageCommand command, ISerializable? payload)
        {
            byte[] bytes = Message.Create(command, payload).ToArray(false);
            await sending.WaitAsync();
            try { await stream.WriteAsync(bytes); }
            finally { sending.Release(); }
        }

        // Once the node has the parent of the attacked height, the honest block of that height is
        // announced to it, the way a peer that has it does. The forged header has the same hash
        // as the honest one, since the hash of a header does not cover its witness: a node that
        // kept the forged header still takes the honest block, so the lie can not lock the node
        // out of the chain. A forged header only fails the verification of its witness, and is
        // not kept.
        Task PushHonestTip(uint height)
        {
            Block? tip = NativeContract.Ledger.GetBlock(system.StoreView, height);
            if (tip is null) return Task.CompletedTask;
            Say($"PUSHED {tip.Index} {tip.Hash}");
            return Send(MessageCommand.Inv, InvPayload.Create(InventoryType.Block, tip.Hash));
        }

        // The block before the attacked height has just been handed out, whichever request asked for
        // it: a node that syncs by height and a node that follows an announcement both get it. The
        // announcement goes out at once, ahead of the attacked height itself, so that it is on the
        // wire while the node under attack is still short of that height. Waiting before announcing
        // it - as this used to - lets a node that syncs at once be done with the chain first, and
        // then the announcement is never seen by anything.
        async Task Announce(Block block)
        {
            if (announced || block.Index + 1 != attackHeight) return;
            announced = true;
            await PushHonestTip(attackHeight);
        }

        try
        {
            while (true)
            {
                (MessageCommand command, byte[] payload) = await ReadMessage(stream);
                uint height = NativeContract.Ledger.CurrentIndex(system.StoreView);
                switch (command)
                {
                    case MessageCommand.Version when !handshaken:
                        // The same handshake the node software makes: a version, then the acknowledgement.
                        await Send(MessageCommand.Version, VersionPayload.Create(protocol.Network, (uint)Random.Shared.NextInt64(1L << 32),
                            "/liar:1.0.0/", new FullNodeCapability(height)));
                        await Send(MessageCommand.Verack, null);
                        handshaken = true;
                        Say("PEER handshake");
                        break;
                    case MessageCommand.Ping when payload.Length >= 12:
                        await Send(MessageCommand.Pong, PingPayload.Create(height, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8))));
                        break;
                    case MessageCommand.GetHeaders when payload.Length >= 6:
                        {
                            uint start = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                            short count = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(4));
                            int asked = count == -1 ? HeadersPayload.MaxHeadersCount : count;
                            List<Header> headers = [];
                            for (int i = 0; i < asked; i++)
                            {
                                Block? block = NativeContract.Ledger.GetBlock(system.StoreView, start + (uint)i);
                                if (block is null) break;
                                headers.Add(block.Index == attackHeight && attack != "none"
                                    ? Forge(block.Header, attack, system, protocol, outsider)
                                    : block.Header);
                            }
                            if (headers.Count > 0)
                                await Send(MessageCommand.Headers, HeadersPayload.Create(headers.ToArray()));
                        }
                        break;
                    case MessageCommand.GetBlockByIndex when payload.Length >= 6:
                        {
                            uint start = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                            short count = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(4));
                            int asked = count == -1 ? InvPayload.MaxHashesCount : count;
                            // The node software answers this request with the blocks themselves, and
                            // the node under attack asks for its blocks by height. Answering with
                            // their hashes instead - as this used to - fills every task slot of the
                            // session with the heights of the very request that was answered, so the
                            // hashes are never asked for and the peer is dropped for saying nothing.
                            for (int i = 0; i < asked; i++)
                            {
                                Block? block = NativeContract.Ledger.GetBlock(system.StoreView, start + (uint)i);
                                if (block is null) break;
                                await Send(MessageCommand.Block, block);
                                await Announce(block);
                            }
                        }
                        break;
                    case MessageCommand.GetData:
                        {
                            InvPayload request = new() { Hashes = [] };
                            MemoryReader reader = new(payload);
                            ((ISerializable)request).Deserialize(ref reader);
                            foreach (UInt256 hash in request.Hashes)
                            {
                                Block? block = NativeContract.Ledger.GetBlock(system.StoreView, hash);
                                if (block is null) continue;
                                await Send(MessageCommand.Block, block);
                                await Announce(block);
                            }
                        }
                        break;
                }
            }
        }
        catch (IOException) { }
        catch (SocketException) { }
        // A message that can not be read at all - bytes that are not a packed payload, a request that
        // is not the payload it claims to be - costs the peer its connection in the node software and
        // nothing else. The liar has to come through the exchange as well as the node under attack
        // does, and says what it dropped so that a failing test shows it.
        catch (Exception e) { Say($"PEER dropped {e.GetType().Name}"); }
        finally
        {
            if (handshaken) Say("PEER closed");
        }
    }

    /// <summary>Reads one message of the node protocol: flags, command, the length of the payload, the payload.</summary>
    private static async Task<(MessageCommand, byte[])> ReadMessage(NetworkStream stream, CancellationToken token = default)
    {
        // Flags, command, and the first byte of the length. That byte is the length itself when it is
        // below 0xFD, and otherwise says how many more bytes the length takes: 0xFD two, 0xFE four,
        // 0xFF eight. Reading the command as the length, as this used to, desynchronizes the stream on
        // the very first message, and the peer never understands a single request after that.
        byte[] head = new byte[3];
        if (!await Fill(stream, head, token)) throw new EndOfStreamException();
        ulong length = head[2];
        switch (head[2])
        {
            case 0xFD: length = BinaryPrimitives.ReadUInt16LittleEndian(await Bytes(stream, 2, token)); break;
            case 0xFE: length = BinaryPrimitives.ReadUInt32LittleEndian(await Bytes(stream, 4, token)); break;
            case 0xFF: length = BinaryPrimitives.ReadUInt64LittleEndian(await Bytes(stream, 8, token)); break;
        }
        if (length > Message.PayloadMaxSize) throw new EndOfStreamException();

        byte[] payload = length == 0 ? [] : await Bytes(stream, (int)length, token);
        // Nothing is unpacked when there is no payload: the node software lets such a message through,
        // and unpacking nothing throws instead of returning nothing.
        if (length > 0 && (head[0] & Compressed) != 0) payload = payload.DecompressLz4(Message.PayloadMaxSize);
        return ((MessageCommand)head[1], payload);
    }

    private static async Task<byte[]> Bytes(NetworkStream stream, int count, CancellationToken token = default)
    {
        byte[] buffer = new byte[count];
        if (!await Fill(stream, buffer, token)) throw new EndOfStreamException();
        return buffer;
    }

    private static async Task<bool> Fill(NetworkStream stream, byte[] buffer, CancellationToken token = default)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int got = await stream.ReadAsync(buffer.AsMemory(read), token);
            if (got == 0) return false;
            read += got;
        }
        return true;
    }

    /// <summary>
    /// The header of the honest block at the attacked height, in the form that leaves out the
    /// verification script, with a signature that does not belong to it: made by an outsider, or
    /// the signatures of the block before it. Everything else about the header stays as it is, so
    /// the only thing wrong with it is the witness.
    /// </summary>
    private static Header Forge(Header honest, string attack, NeoSystem system, ProtocolSettings protocol, KeyPair outsider)
    {
        Header forged = new()
        {
            Version = honest.Version,
            PrevHash = honest.PrevHash,
            MerkleRoot = honest.MerkleRoot,
            Timestamp = honest.Timestamp,
            Nonce = honest.Nonce,
            Index = honest.Index,
            PrimaryIndex = honest.PrimaryIndex,
            NextConsensus = honest.NextConsensus,
            Witness = new Witness { VerificationScript = ReadOnlyMemory<byte>.Empty },
        };
        switch (attack)
        {
            case "outsider":
                using (ScriptBuilder sb = new())
                    forged.Witness.InvocationScript = sb.EmitPush(forged.Sign(outsider, protocol.Network)).ToArray();
                break;
            case "replay":
                Block? previous = NativeContract.Ledger.GetBlock(system.StoreView, honest.Index - 1);
                forged.Witness.InvocationScript = previous?.Header.Witness.InvocationScript.ToArray() ?? [];
                break;
        }
        Say($"FORGED {attack} {forged.Index} {forged.Hash}");
        return forged;
    }

    #endregion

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
