// Copyright (C) 2015-2026 The Neo Project.
//
// EnumerationPageTests.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Akka.Actor;
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Plugins.RestServer.Controllers.v1;
using Neo.Plugins.RestServer.Exceptions;
using Neo.Plugins.RestServer.Helpers;

namespace Neo.Plugins.RestServer.Tests;

[TestClass]
public class EnumerationPageTests
{
    [TestMethod]
    public async Task GetBlocksIncludesGenesisOnShortAndFinalPages()
    {
        var settings = ProtocolSettings.Default with
        {
            StandbyCommittee = [Neo.Cryptography.ECC.ECCurve.Secp256r1.G],
            ValidatorsCount = 1
        };
        using var system = new NeoSystem(settings);
        var controller = new LedgerController(system);

        static Block NextBlock(Block previous) => new()
        {
            Header = new Header
            {
                Index = previous.Index + 1,
                PrevHash = previous.Hash,
                MerkleRoot = UInt256.Zero,
                Timestamp = previous.Timestamp + 1,
                NextConsensus = previous.NextConsensus,
                Witness = new Witness()
            },
            Transactions = []
        };

        static uint[] Heights(IActionResult result)
        {
            var page = Assert.IsInstanceOfType<OkObjectResult>(result);
            return Assert.IsInstanceOfType<IEnumerable<Header>>(page.Value).Select(h => h.Index).ToArray();
        }

        Assert.AreSequenceEqual(new uint[] { 0 }, Heights(controller.GetBlocks()));
        var first = NextBlock(system.GenesisBlock);
        await system.Blockchain.Ask(new Blockchain.Import([first, NextBlock(first)], Verify: false));
        Assert.AreSequenceEqual(new uint[] { 2, 1, 0 }, Heights(controller.GetBlocks()));
        Assert.AreSequenceEqual(new uint[] { 2, 1 }, Heights(controller.GetBlocks(1, 2)));
        Assert.AreSequenceEqual(new uint[] { 0 }, Heights(controller.GetBlocks(2, 2)));
        Assert.IsInstanceOfType<NoContentResult>(controller.GetBlocks(3, 2));
        Assert.IsInstanceOfType<NoContentResult>(controller.GetBlocks(2_147_483_649, 2));
    }

    [TestMethod]
    public void GetOffset_AcceptsPagesWithinBudget()
    {
        RestServerSettings.Load(TestUtility.CreateConfigurationFromJson("{}").GetSection("PluginConfiguration"));
        Assert.AreEqual(0, EnumerationPage.GetOffset(1, 50));
        Assert.AreEqual(950, EnumerationPage.GetOffset(20, 50));
        Assert.AreEqual(995, EnumerationPage.GetOffset(200, 5, 5));
    }

    [TestMethod]
    public void GetOffset_RejectsOversizedAndOverflowingPages()
    {
        RestServerSettings.Load(TestUtility.CreateConfigurationFromJson("{}").GetSection("PluginConfiguration"));
        Assert.ThrowsExactly<InvalidParameterRangeException>(() => EnumerationPage.GetOffset(21, 50));
        Assert.ThrowsExactly<InvalidParameterRangeException>(() => EnumerationPage.GetOffset(int.MaxValue, 50));
        Assert.ThrowsExactly<InvalidParameterRangeException>(() => EnumerationPage.GetOffset(1, 51));
        Assert.ThrowsExactly<InvalidParameterRangeException>(() => EnumerationPage.GetOffset(1, 6, 5));
        Assert.ThrowsExactly<InvalidParameterRangeException>(() => EnumerationPage.GetOffset(0, 5));
    }
}
