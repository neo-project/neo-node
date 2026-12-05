// Copyright (C) 2015-2026 The Neo Project.
//
// UT_ImplicitBlockWitness_TwoNodes.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Neo.SmartContract.Native;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Neo.Plugins.DBFTPlugin.Tests;

/// <summary>
/// Nodes in separate processes, connected over real TCP connections: one of them produces the
/// chain with the consensus service of this plugin, the others start from the genesis block and
/// sync it. The activation of <c>Iara</c> is scheduled by a committee transaction inside a block,
/// so a syncing node only learns the activation height while it is catching up - the case no
/// other test covers, because every other one writes the record into the genesis state.
/// </summary>
[TestClass]
[DoNotParallelize]
public class UT_ImplicitBlockWitness_TwoNodes
{
    private const uint Target = 12;

    private static readonly object s_buildLock = new();
    private static string? s_host;
    private static string? s_withoutTheRule;

    [TestMethod]
    public void TwoNodes_NoSwitchSet_TakesTheNewFormAtTheActivationHeight()
    {
        // The host sets no switch: this is the default an operator gets after upgrading.
        List<BlockLine> synced = RunTwoNodes(explicitWitness: false);

        // The activation height is the one the committee scheduled inside a block, and the
        // syncing node read it from that block.
        uint activation = synced[^1].Scheduled;
        Assert.IsTrue(activation > 0, "the syncing node learned the activation height from the chain");
        foreach (BlockLine block in synced)
        {
            Assert.AreEqual(activation, block.Scheduled, $"scheduled at {block.Index}");
            Assert.AreEqual(block.Index >= activation, block.Iara, $"the rule in force at {block.Index}");
            // The rule takes effect at once: the first block at the activation height already leaves the script out.
            Assert.AreEqual(block.Index >= activation, !block.Script, $"the witness of {block.Index}");
        }
        Assert.IsTrue(synced.Any(b => b.Script), "the blocks before the activation carry a verification script");
        Assert.IsTrue(synced.Any(b => !b.Script), "the blocks from the activation on leave it out");
    }

    [TestMethod]
    public void TwoNodes_SwitchedOffToRollBack_ProducesExplicitBlocksAcrossTheActivation()
    {
        List<BlockLine> synced = RunTwoNodes(explicitWitness: true);

        uint activation = synced[^1].Scheduled;
        Assert.IsTrue(activation > 0, "the syncing node learned the activation height from the chain");
        Assert.IsTrue(synced.Any(b => b.Iara), "the chain crossed the activation");
        // Rolling back needs no change on chain: with the switch off every block keeps carrying its
        // script, and the node that verifies by the rule still accepts each one.
        Assert.IsTrue(synced.All(b => b.Script), "every block carries its verification script");
    }

    [TestMethod]
    public void FourNodes_TheFarthestNodeSyncsThroughTwoRelays()
    {
        string host = EnsureHostBuilt();
        using Nodes nodes = new();
        int producerPort = FreePort(), relay1Port = FreePort(), relay2Port = FreePort(), relay3Port = FreePort();

        // A line: the producer is only known to the first relay, the first only to the second, and
        // the second only to the third. Whatever the third node gets has been handed on twice.
        Node producer = nodes.Start(host, Producer(producerPort));
        Assert.IsTrue(producer.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the producing node did not start:{Environment.NewLine}{producer.Dump()}");
        Node relay1 = nodes.Start(host, Syncer(relay1Port, producerPort));
        Assert.IsTrue(relay1.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the first relay did not start:{Environment.NewLine}{relay1.Dump()}");
        Node relay2 = nodes.Start(host, Syncer(relay2Port, relay1Port));
        Assert.IsTrue(relay2.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the second relay did not start:{Environment.NewLine}{relay2.Dump()}");
        Node relay3 = nodes.Start(host, Syncer(relay3Port, relay2Port));
        Assert.IsTrue(relay3.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the third node did not start:{Environment.NewLine}{relay3.Dump()}");

        foreach (Node node in new[] { relay1, relay2, relay3 })
            Assert.IsTrue(node.WaitFor("DONE", TimeSpan.FromSeconds(240)), $"a syncing node did not reach the target:{Environment.NewLine}{node.Dump()}");

        // The topology held for the whole run: nobody skipped a hop and talked to the producer directly.
        Assert.AreEqual(Ports(producerPort, relay2Port), Peers(relay1), "the peers of the first relay");
        Assert.AreEqual(Ports(relay1Port, relay3Port), Peers(relay2), "the peers of the second relay");
        Assert.AreEqual(Ports(relay2Port), Peers(relay3), "the peers of the third node");
        Assert.AreEqual(Ports(relay1Port), Peers(producer), "the peers of the producer");

        // Every node holds the chain of the farthest one, across the activation height.
        List<BlockLine> chain = Blocks(relay3);
        foreach (Node node in new[] { producer, relay1, relay2 })
            AssertHolds(chain, node, "a node closer to the producer");
        uint activation = chain[^1].Scheduled;
        Assert.IsTrue(activation > 0, "the syncing nodes learned the activation height from the chain");
        Assert.IsTrue(chain.Any(b => b.Script) && chain.Any(b => !b.Script), "the chain crosses the activation");
    }

    [TestMethod]
    public void TwoNodes_NodeWithoutTheRule_StopsAtTheFirstBlockWithoutTheScript()
    {
        string host = EnsureHostBuilt();
        string? withoutTheRule = BuildHostWithoutTheRule();

        using Nodes nodes = new();
        int producerPort = FreePort(), oldPort = FreePort();
        Node producer = nodes.Start(host, Producer(producerPort));
        Assert.IsTrue(producer.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the producing node did not start:{Environment.NewLine}{producer.Dump()}");
        // A node that runs the Neo library as shipped: it has the hardfork, not the rule that comes with it.
        Node old = nodes.Start(withoutTheRule!, $"--role syncer --port {oldPort} --seed 127.0.0.1:{producerPort} --target {Target} --timeout 30");
        Assert.IsTrue(old.WaitFor("TIMEOUT", TimeSpan.FromSeconds(90)), $"the node without the rule did not report where it stopped:{Environment.NewLine}{old.Dump()}");

        List<BlockLine> taken = Blocks(old);
        Assert.IsTrue(taken.Count > 0, $"the node without the rule persisted nothing:{Environment.NewLine}{old.Dump()}");
        // The producing node goes on producing, and it hands a block to its peers before its own report
        // loop has printed it: its lines are read once it has reported the height the other node reached.
        Assert.IsTrue(producer.WaitForBlock(taken[^1].Index, TimeSpan.FromSeconds(60)),
            $"the producing node did not report block {taken[^1].Index}:{Environment.NewLine}{producer.Dump()}");
        List<BlockLine> chain = Blocks(producer);
        uint activation = chain[^1].Scheduled;
        Assert.IsTrue(activation > 0, "the producing node scheduled the activation");

        // It took everything up to the activation and not one block more.
        Assert.AreEqual(activation - 1, taken[^1].Index, "the last block the node without the rule took");
        Assert.IsTrue(taken.All(b => b.Script), "no block without the script was ever persisted");
        AssertHolds(taken, producer, "the producing node");
        Assert.IsTrue(old.Lines.Any(l => l.StartsWith($"TIMEOUT {activation - 1}", StringComparison.Ordinal)), $"the node without the rule is where it stopped:{Environment.NewLine}{old.Dump()}");
    }

    [TestMethod]
    public void TwoNodes_RolledBackForm_StillSyncsOnANodeWithoutTheRule()
    {
        string host = EnsureHostBuilt();
        string? withoutTheRule = BuildHostWithoutTheRule();

        using Nodes nodes = new();
        int producerPort = FreePort(), oldPort = FreePort();
        Node producer = nodes.Start(host, Producer(producerPort) + " --explicit-witness");
        Assert.IsTrue(producer.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the producing node did not start:{Environment.NewLine}{producer.Dump()}");
        Node old = nodes.Start(withoutTheRule!, $"--role syncer --port {oldPort} --seed 127.0.0.1:{producerPort} --target {Target} --timeout 120");
        Assert.IsTrue(old.WaitFor("DONE", TimeSpan.FromSeconds(240)), $"the node without the rule did not sync the rolled-back chain:{Environment.NewLine}{old.Dump()}");

        // The rollback form is the one a node without the rule can follow: with the switch off the
        // producing node is back to the blocks every node takes.
        List<BlockLine> taken = Blocks(old);
        Assert.IsTrue(taken.All(b => b.Script), "every block carries its verification script");
        Assert.IsTrue(taken.Any(b => b.Iara), "the chain crossed the activation");
        AssertHolds(taken, producer, "the producing node");
    }

    [TestMethod]
    [DataRow("outsider")]
    [DataRow("replay")]
    [DataRow("none")]
    public void LiarPeer_AForgedScriptlessHeaderIsNotTakenForTheRealOne(string attack)
    {
        string host = EnsureHostBuilt();
        const uint LiarHeight = 13;
        using Nodes nodes = new();
        int producerPort = FreePort(), liarPort = FreePort(), liarServe = FreePort(), victimPort = FreePort();

        Node producer = nodes.Start(host, Producer(producerPort));
        Assert.IsTrue(producer.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the producing node did not start:{Environment.NewLine}{producer.Dump()}");
        // The liar holds the honest chain and is the only peer the victim ever connects to.
        Node liar = nodes.Start(host,
            $"--role liar --port {liarPort} --seed 127.0.0.1:{producerPort} --target {LiarHeight} --serve {liarServe} --attack {attack} --attack-height {LiarHeight} --timeout 150");
        Assert.IsTrue(liar.WaitFor("SERVING", TimeSpan.FromSeconds(120)), $"the liar did not get the chain:{Environment.NewLine}{liar.Dump()}");

        Node victim = nodes.Start(host, Syncer(victimPort, liarServe, LiarHeight, 120));
        Assert.IsTrue(victim.WaitFor("DONE", TimeSpan.FromSeconds(240)), $"the victim did not reach the target:{Environment.NewLine}VICTIM{Environment.NewLine}{victim.Dump()}{Environment.NewLine}LIAR{Environment.NewLine}{liar.Dump()}");

        // The victim never reached the producer or the liar's own node: the liar's socket is all it talked to.
        string talkedTo = Peers(victim);
        Assert.IsFalse(talkedTo.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(producerPort.ToString()), $"the victim reached the producer:{Environment.NewLine}{victim.Dump()}");
        Assert.IsFalse(talkedTo.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(liarPort.ToString()), $"the victim reached the liar's node:{Environment.NewLine}{victim.Dump()}");
        if (attack != "none")
        {
            Assert.IsTrue(liar.Lines.Any(l => l.StartsWith($"FORGED {attack} {LiarHeight} ", StringComparison.Ordinal)), $"the liar handed out a forged header:{Environment.NewLine}{liar.Dump()}");
        }
        Assert.IsTrue(liar.Lines.Any(l => l.StartsWith($"PUSHED {LiarHeight} ", StringComparison.Ordinal)), $"the liar announced the honest block:{Environment.NewLine}{liar.Dump()}");

        // The victim ends on the honest chain, the one the producer made and the liar holds, with
        // the block at the attacked height included and in the form without the script.
        List<BlockLine> chain = Blocks(liar);
        Assert.AreEqual(LiarHeight, chain[^1].Index, "the liar's chain");
        AssertHolds(chain, victim, "the victim");
        AssertHolds(chain, producer, "the producer");
        uint activation = chain[^1].Scheduled;
        Assert.IsTrue(activation > 0 && activation < LiarHeight, "the attacked height is one where a block leaves its script out");
        Assert.IsFalse(chain.Single(b => b.Index == LiarHeight).Script, "the attacked block itself has no script");
    }

    [TestMethod]
    public void TwoNodes_Election_HandoverOfTheValidatorSeatAcrossTheActivation()
    {
        string host = EnsureHostBuilt();
        using Nodes nodes = new();
        int producerPort = FreePort(), syncerPort = FreePort();
        Node producer = nodes.Start(host, Producer(producerPort) + " --election");
        Assert.IsTrue(producer.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the producing node did not start:{Environment.NewLine}{producer.Dump()}");
        Node syncer = nodes.Start(host, Syncer(syncerPort, producerPort));
        Assert.IsTrue(syncer.WaitFor("DONE", TimeSpan.FromSeconds(240)), $"the syncing node did not reach the target:{Environment.NewLine}{syncer.Dump()}");
        Assert.IsTrue(producer.WaitFor("VOTED", TimeSpan.FromSeconds(30)), $"the vote was not sent:{Environment.NewLine}{producer.Dump()}");

        List<BlockLine> chain = Blocks(syncer);
        uint activation = chain[^1].Scheduled;
        Assert.AreEqual(5u, activation, "the hardfork is scheduled in block 1 and takes effect four blocks later");
        // The committee has two seats, so the election is held when block 4 is persisted. Block 4 is
        // the last of its epoch: its NextConsensus already names the validator that was voted in, and
        // from block 5 on that key signs. Block 5 is also the first block without its script.
        Assert.AreEqual(chain[0].Next, chain[1].Next, "blocks 1 and 2 point at the same validator");
        Assert.AreEqual(chain[1].Next, chain[2].Next, "blocks 2 and 3 point at the same validator");
        Assert.AreNotEqual(chain[2].Next, chain[3].Next, "block 4 names the next validator");
        Assert.IsTrue(chain.Skip(3).All(b => b.Next == chain[3].Next), "every block from 4 on names the validator that was voted in");
        Assert.IsFalse(chain[4].Script, "the first block of the new validator leaves its script out");
        Assert.IsTrue(chain.Take(4).All(b => b.Script), "the blocks before the activation carry their script");
        Assert.IsTrue(chain.Skip(4).All(b => !b.Script), "the blocks from the activation on leave it out");
        AssertHolds(chain, producer, "the producing node");
    }

    private static void RequireTheRule()
    {
        if (typeof(NeoToken).GetMethod("GetNextBlockVerificationScript") is null)
            Assert.Inconclusive("The Neo library this test runs on predates the rule for a block witness without a verification script.");
    }

    /// <summary>Runs the producing node and a node syncing from genesis; returns what the latter persisted.</summary>
    private static List<BlockLine> RunTwoNodes(bool explicitWitness)
    {
        string host = EnsureHostBuilt();
        using Nodes nodes = new();
        int producerPort = FreePort(), syncerPort = FreePort();
        Node producer = nodes.Start(host, Producer(producerPort) + (explicitWitness ? " --explicit-witness" : ""));
        Assert.IsTrue(producer.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the producing node did not start:{Environment.NewLine}{producer.Dump()}");
        // Nothing is scheduled in the genesis block: the activation height comes from a block.
        Assert.AreEqual(0u, Scheduled(producer), "the producing node starts without a scheduled activation");

        Node syncer = nodes.Start(host, Syncer(syncerPort, producerPort, Target, 180));
        Assert.IsTrue(syncer.WaitFor("DONE", TimeSpan.FromSeconds(240)), $"the syncing node did not reach the target:{Environment.NewLine}{syncer.Dump()}");
        Assert.AreEqual(0u, Scheduled(syncer), "the syncing node starts without a scheduled activation");

        List<BlockLine> synced = Blocks(syncer);
        Assert.IsTrue(synced.Count >= Target, $"the syncing node persisted {synced.Count} blocks");
        for (int i = 0; i < synced.Count; i++)
            Assert.AreEqual((uint)(i + 1), synced[i].Index, "the syncing node persisted every height in sequence");

        // Both nodes hold the same chain.
        AssertHolds(synced, producer, "the producing node");
        return synced;
    }

    private static string Producer(int port) =>
        $"--role producer --port {port} --target 1000000 --timeout 600 --delay 4";

    private static string Syncer(int port, int seed, uint target = Target, int timeout = 180) =>
        $"--role syncer --port {port} --seed 127.0.0.1:{seed} --target {target} --timeout {timeout}";

    private sealed record BlockLine(uint Index, string Hash, bool Script, bool Iara, uint Scheduled, string Next);

    private static List<BlockLine> Blocks(Node node) =>
        [.. node.Lines.Where(l => l.StartsWith("BLOCK ", StringComparison.Ordinal)).Select(l =>
        {
            string[] parts = l.Split(' ');
            return new BlockLine(uint.Parse(parts[1]), parts[2], parts[3] == "script=1", parts[4] == "iara=1",
                uint.Parse(parts[5]["scheduled=".Length..]), parts[6]["next=".Length..]);
        })];

    /// <summary>Every port a node was ever connected to, as one sorted list.</summary>
    private static string Peers(Node node)
    {
        IEnumerable<int> ports = node.Lines
            .Where(l => l.StartsWith("PEERS [", StringComparison.Ordinal))
            .SelectMany(l => l["PEERS [".Length..].TrimEnd(']').Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Select(int.Parse)
            // A peer that has not said which port it listens on yet counts as none.
            .Where(p => p > 0);
        return Ports([.. ports]);
    }

    private static string Ports(params int[] ports) => string.Join(",", ports.Distinct().OrderBy(p => p));

    /// <summary>
    /// Every block of <paramref name="reference"/> is on <paramref name="node"/>, with the same hash. The
    /// node is asked for the last of them first: a node that is still producing hands a block to its peers
    /// as soon as it is persisted, which is before its own report loop has printed it, so the lines it has
    /// printed so far can not be taken for the chain it holds.
    /// </summary>
    private static void AssertHolds(List<BlockLine> reference, Node node, string whose)
    {
        if (reference.Count > 0)
            Assert.IsTrue(node.WaitForBlock(reference[^1].Index, TimeSpan.FromSeconds(60)),
                $"{whose} did not report block {reference[^1].Index}:{Environment.NewLine}{node.Dump()}");

        List<BlockLine> held = Blocks(node);
        foreach (BlockLine block in reference)
        {
            BlockLine? other = held.Find(b => b.Index == block.Index);
            Assert.IsNotNull(other, $"{whose} does not have block {block.Index}");
            Assert.AreEqual(block.Hash, other!.Hash, $"{whose}, block {block.Index}");
        }
    }

    private static uint Scheduled(Node node)
    {
        string? line = node.Lines.FirstOrDefault(l => l.StartsWith("GENESIS-SCHEDULED ", StringComparison.Ordinal));
        Assert.IsNotNull(line, $"the node did not report the state of its genesis block:{Environment.NewLine}{node.Dump()}");
        return uint.Parse(line!["GENESIS-SCHEDULED ".Length..]);
    }

    /// <summary>Builds the node host once for all the tests, against the library the tests run on.</summary>
    private static string EnsureHostBuilt()
    {
        RequireTheRule();
        lock (s_buildLock)
        {
            if (s_host is not null) return s_host;
            string root = RepoRoot();
            string project = Path.Combine(root, "tests", "Neo.Plugins.DBFTPlugin.NodeHost", "Neo.Plugins.DBFTPlugin.NodeHost.csproj");
            string host = Path.Combine(root, "tests", "Neo.Plugins.DBFTPlugin.NodeHost", "bin", "Debug", "net10.0", "Neo.Plugins.DBFTPlugin.NodeHost.dll");

            (int code, string output) = Run("dotnet", $"build \"{project}\" -c Debug -nologo -v q", root);
            Assert.AreEqual(0, code, $"the node host did not build (exit {code}):{Environment.NewLine}{output}");
            s_host = host;
            return host;
        }
    }

    /// <summary>
    /// Builds the node host a second time, against the Neo package as shipped, into its own
    /// directories: a node that has not upgraded to the rule. Returns <see langword="null"/> when
    /// the library the tests run on is that package, because then the two builds are the same node.
    /// </summary>
    private static string? BuildHostWithoutTheRule()
    {
        lock (s_buildLock)
        {
            if (s_withoutTheRule is not null) return s_withoutTheRule;
            s_withoutTheRule = BuildWithoutTheRule();
            return s_withoutTheRule;
        }
    }

    private static string? BuildWithoutTheRule()
    {
        string root = RepoRoot();
        string folder = Path.Combine(root, "tests", "Neo.Plugins.DBFTPlugin.NodeHost");
        string host = Path.Combine(folder, "bin", "WithoutTheRule", "net10.0", "Neo.Plugins.DBFTPlugin.NodeHost.dll");

        (int code, string output) = Run("dotnet",
            $"build \"{Path.Combine(folder, "Neo.Plugins.DBFTPlugin.NodeHost.csproj")}\" -c Debug -nologo -v q" +
            $" -p:DirectoryBuildPropsPath=\"{Path.Combine(folder, "WithoutTheRule.Directory.Build.props")}\"" +
            " -p:BaseIntermediateOutputPath=obj/WithoutTheRule/" +
            $" -o \"{Path.Combine(folder, "bin", "WithoutTheRule", "net10.0")}\"", root);
        Assert.AreEqual(0, code, $"the node host without the rule did not build (exit {code}):{Environment.NewLine}{output}");

        // The library is what tells the two nodes apart. Same bytes, same node, nothing to compare.
        string shipped = Path.Combine(folder, "bin", "WithoutTheRule", "net10.0", "Neo.dll");
        string upgraded = Path.Combine(folder, "bin", "Debug", "net10.0", "Neo.dll");
        if (File.Exists(shipped) && File.Exists(upgraded) && File.ReadAllBytes(shipped).AsSpan().SequenceEqual(File.ReadAllBytes(upgraded)))
        {
            Assert.Inconclusive("The Neo library this test runs on is the shipped package, so a node without the rule cannot be told from one with it.");
            return null;
        }
        return host;
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "neo-node.sln")))
            dir = dir.Parent;
        Assert.IsNotNull(dir, "the root of the repository was not found");
        return dir!.FullName;
    }

    private static int FreePort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static (int, string) Run(string fileName, string arguments, string workingDirectory)
    {
        using Process process = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        // Both pipes are drained at the same time. Reading one to the end before touching the other
        // deadlocks as soon as the child fills the pipe nobody reads: it blocks on the write, never
        // closes the pipe being read, and the test waits forever on a process that is idle.
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(180_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>The nodes of one test, all of them stopped when the test is over.</summary>
    private sealed class Nodes : IDisposable
    {
        private readonly ConcurrentQueue<Node> _nodes = new();

        public Node Start(string host, string arguments)
        {
            Node node = new(host, arguments, RepoRoot());
            _nodes.Enqueue(node);
            return node;
        }

        public void Dispose()
        {
            foreach (Node node in _nodes) node.Dispose();
        }
    }

    /// <summary>A node host process, with everything it printed collected.</summary>
    private sealed class Node : IDisposable
    {
        private readonly Process _process;
        private readonly ConcurrentQueue<string> _lines = new();

        public Node(string host, string arguments, string workingDirectory)
        {
            _process = Process.Start(new ProcessStartInfo("dotnet", $"\"{host}\" {arguments}")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) _lines.Enqueue(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _lines.Enqueue("ERR " + e.Data); };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        public string[] Lines => [.. _lines];

        public string Dump() => string.Join(Environment.NewLine, _lines);

        public bool WaitFor(string prefix, TimeSpan timeout)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                if (_lines.Any(l => l.StartsWith(prefix, StringComparison.Ordinal))) return true;
                if (_process.HasExited)
                {
                    // The process is gone, but the lines it wrote last are still on their way, and what a
                    // node says just before it exits is exactly what is being waited for: they are read first.
                    _process.WaitForExit();
                    return _lines.Any(l => l.StartsWith(prefix, StringComparison.Ordinal));
                }
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>Waits until the node has reported the block of <paramref name="index"/>.</summary>
        public bool WaitForBlock(uint index, TimeSpan timeout) => WaitFor($"BLOCK {index} ", timeout);

        public void Stop()
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }

        public void Dispose()
        {
            Stop();
            _process.Dispose();
        }
    }
}
