using Microsoft.VisualStudio.TestTools.UnitTesting;
using Neo.SmartContract.Native;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Neo.Plugins.DBFTPlugin.Tests;

/// <summary>
/// Two nodes in two processes, connected over a real TCP connection: one of them produces the
/// chain with the consensus service of this plugin, the other starts from the genesis block and
/// syncs it. The activation of <c>Iara</c> is scheduled by a committee transaction inside a block,
/// so the syncing node only learns the activation height while it is catching up - the case no
/// other test covers, because every other one writes the record into the genesis state.
/// </summary>
[TestClass]
public class UT_ImplicitBlockWitness_TwoNodes
{
    private const uint Target = 12;

    [TestMethod]
    public void TwoNodes_SyncerFromGenesis_CarriesTheChainAcrossTheActivationHeight()
    {
        if (typeof(NeoToken).GetMethod("GetNextBlockVerificationScript") is null)
            Assert.Inconclusive("The Neo library this test runs on predates the rule for a block witness without a verification script.");

        string root = RepoRoot();
        string project = Path.Combine(root, "tests", "Neo.Plugins.DBFTPlugin.NodeHost", "Neo.Plugins.DBFTPlugin.NodeHost.csproj");
        string host = Path.Combine(root, "tests", "Neo.Plugins.DBFTPlugin.NodeHost", "bin", "Debug", "net10.0", "Neo.Plugins.DBFTPlugin.NodeHost.dll");

        (int code, string output) = Run("dotnet", $"build \"{project}\" -c Debug -nologo -v q", root);
        Assert.AreEqual(0, code, $"the node host did not build:{Environment.NewLine}{output}");

        int producerPort = FreePort(), syncerPort = FreePort();
        using Node producer = new(host, $"--role producer --port {producerPort} --target 1000000 --timeout 600 --delay 4", root);
        try
        {
            Assert.IsTrue(producer.WaitFor("READY", TimeSpan.FromSeconds(60)), $"the producing node did not start:{Environment.NewLine}{producer.Dump()}");
            // Nothing is scheduled in the genesis block: the activation height comes from a block.
            Assert.AreEqual(0u, Scheduled(producer), "the producing node starts without a scheduled activation");

            using Node syncer = new(host, $"--role syncer --port {syncerPort} --seed 127.0.0.1:{producerPort} --target {Target} --timeout 180", root);
            Assert.IsTrue(syncer.WaitFor("DONE", TimeSpan.FromSeconds(240)), $"the syncing node did not reach the target:{Environment.NewLine}{syncer.Dump()}");
            Assert.AreEqual(0u, Scheduled(syncer), "the syncing node starts without a scheduled activation");

            List<BlockLine> synced = Blocks(syncer);
            List<BlockLine> produced = Blocks(producer);
            Assert.IsTrue(synced.Count >= Target, $"the syncing node persisted {synced.Count} blocks");
            for (int i = 0; i < synced.Count; i++)
                Assert.AreEqual((uint)(i + 1), synced[i].Index, "the syncing node persisted every height in sequence");

            // The activation height is the one the committee scheduled inside a block, and the
            // syncing node read it from that block.
            uint activation = synced[^1].Scheduled;
            Assert.IsTrue(activation > 0, "the syncing node learned the activation height from the chain");
            foreach (BlockLine block in synced)
            {
                Assert.AreEqual(activation, block.Scheduled, $"scheduled at {block.Index}");
                Assert.AreEqual(block.Index >= activation, block.Iara, $"the rule in force at {block.Index}");
                Assert.AreEqual(block.Index >= activation, !block.Script, $"the witness of {block.Index}");
            }
            Assert.IsTrue(synced.Any(b => b.Script), "the blocks before the activation carry a verification script");
            Assert.IsTrue(synced.Any(b => !b.Script), "the blocks from the activation on leave it out");

            // Both nodes hold the same chain.
            foreach (BlockLine block in synced)
            {
                BlockLine? other = produced.Find(b => b.Index == block.Index);
                Assert.IsNotNull(other, $"the producing node has block {block.Index}");
                Assert.AreEqual(other!.Hash, block.Hash, $"block {block.Index}");
            }
        }
        finally
        {
            producer.Stop();
        }
    }

    private sealed record BlockLine(uint Index, string Hash, bool Script, bool Iara, uint Scheduled);

    private static List<BlockLine> Blocks(Node node) =>
        [.. node.Lines.Where(l => l.StartsWith("BLOCK ", StringComparison.Ordinal)).Select(l =>
        {
            string[] parts = l.Split(' ');
            return new BlockLine(uint.Parse(parts[1]), parts[2], parts[3] == "script=1", parts[4] == "iara=1",
                uint.Parse(parts[5]["scheduled=".Length..]));
        })];

    private static uint Scheduled(Node node)
    {
        string? line = node.Lines.FirstOrDefault(l => l.StartsWith("GENESIS-SCHEDULED ", StringComparison.Ordinal));
        Assert.IsNotNull(line, $"the node did not report the state of its genesis block:{Environment.NewLine}{node.Dump()}");
        return uint.Parse(line!["GENESIS-SCHEDULED ".Length..]);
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
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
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
                if (_process.HasExited) return _lines.Any(l => l.StartsWith(prefix, StringComparison.Ordinal));
                Thread.Sleep(100);
            }
            return false;
        }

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
