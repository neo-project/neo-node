// Copyright (C) 2015-2026 The Neo Project.
//
// UT_TransferResultLimit.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.IO;
using Neo.Json;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.RpcServer.Model;
using Neo.Plugins.Trackers;
using Neo.Plugins.Trackers.NEP_11;
using Neo.Plugins.Trackers.NEP_17;

namespace Neo.Plugins.TokensTracker.Tests;

[TestClass]
public class UT_TransferResultLimit
{
    [TestMethod]
    public void TransferRpcReturnsLatestRecordsWhenLimited()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(1);
        var asset = Address(3);
        foreach (ulong timestamp in new ulong[] { 1000, 1001, 1002, 1003 })
        {
            foreach (byte prefix in new byte[] { 0xe9, 0xea })
                PutTransfer(store, prefix, new Nep17TransferKey(user, timestamp, asset, 0));
            foreach (byte prefix in new byte[] { 0xf9, 0xfa })
                PutTransfer(store, prefix, new Nep11TransferKey(user, timestamp, asset, new byte[] { 1 }, 0));
        }

        var address = new Address(user, system.Settings.AddressVersion);
        using var nep17 = new Nep17Tracker(store, 2, true, system);
        using var nep11 = new Nep11Tracker(store, 2, true, system);

        var nep17Transfers = nep17.GetNep17Transfers(address, 1000, 1004);
        var nep11Transfers = nep11.GetNep11Transfers(address, 1000, 1004);
        CollectionAssert.AreEqual(new ulong[] { 1003, 1002 }, JsonTimestamps((JArray)nep17Transfers["sent"]!));
        CollectionAssert.AreEqual(new ulong[] { 1003, 1002 }, JsonTimestamps((JArray)nep17Transfers["received"]!));
        CollectionAssert.AreEqual(new ulong[] { 1003, 1002 }, JsonTimestamps((JArray)nep11Transfers["sent"]!));
        CollectionAssert.AreEqual(new ulong[] { 1003, 1002 }, JsonTimestamps((JArray)nep11Transfers["received"]!));
    }

    [TestMethod]
    public void TransferRpcIncludesMaximumTimestamp()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(0xff);
        var asset = Address(3);
        PutTransfer(store, 0xea, new Nep17TransferKey(user, ulong.MaxValue - 1, asset, 0), 1);
        PutTransfer(store, 0xea, new Nep17TransferKey(user, ulong.MaxValue, asset, 0), 2);

        using var tracker = new Nep17Tracker(store, 2, true, system);
        var address = new Address(user, system.Settings.AddressVersion);
        var received = (JArray)tracker.GetNep17Transfers(address, ulong.MaxValue - 1, ulong.MaxValue)["received"]!;

        Assert.HasCount(2, received);
        Assert.AreEqual(2, received[0]!["blockindex"]!.AsNumber());
        Assert.AreEqual(1, received[1]!["blockindex"]!.AsNumber());
    }

    [TestMethod]
    public void TransferRpcPreservesEqualTimestampOrderWhenLimited()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(1);
        var asset = Address(3);
        foreach (var (timestamp, index) in new (ulong, uint)[] { (1000, 0), (2000, 0), (3000, 0), (3000, 1) })
        {
            foreach (byte prefix in new byte[] { 0xe9, 0xea })
                PutTransfer(store, prefix, new Nep17TransferKey(user, timestamp, asset, index));
            foreach (byte prefix in new byte[] { 0xf9, 0xfa })
                PutTransfer(store, prefix, new Nep11TransferKey(user, timestamp, asset, new byte[] { 1 }, index));
        }

        var address = new Address(user, system.Settings.AddressVersion);
        using var nep17 = new Nep17Tracker(store, 3, true, system);
        using var nep11 = new Nep11Tracker(store, 3, true, system);

        var nep17Transfers = nep17.GetNep17Transfers(address, 1000, 3000);
        var nep11Transfers = nep11.GetNep11Transfers(address, 1000, 3000);
        var expected = new[] { "3000/0", "3000/1", "2000/0" };
        foreach (var side in new[] { "sent", "received" })
        {
            CollectionAssert.AreEqual(expected, JsonEntries((JArray)nep17Transfers[side]!), $"NEP-17 {side}");
            CollectionAssert.AreEqual(expected, JsonEntries((JArray)nep11Transfers[side]!), $"NEP-11 {side}");
        }
    }

    [TestMethod]
    [DataRow(false, 0u, 1u)]
    [DataRow(true, 255u, 256u)]
    public void TransferRpcSelectsLatestNotificationWithinTimestamp(bool sameAsset, uint earlierIndex, uint laterIndex)
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(1);
        var asset = Address(3);
        var earlierAsset = sameAsset ? asset : Address(0xff);
        foreach (var (timestamp, transferAsset, index) in new (ulong, UInt160, uint)[]
        {
            (1000, asset, 0), (2000, earlierAsset, earlierIndex), (2000, asset, laterIndex), (3000, asset, 0),
        })
        {
            foreach (byte prefix in new byte[] { 0xe9, 0xea })
                PutTransfer(store, prefix, new Nep17TransferKey(user, timestamp, transferAsset, index));
            foreach (byte prefix in new byte[] { 0xf9, 0xfa })
                PutTransfer(store, prefix, new Nep11TransferKey(user, timestamp, transferAsset, new byte[] { 1 }, index));
        }

        var address = new Address(user, system.Settings.AddressVersion);
        foreach (uint limit in new uint[] { 1, 2 })
        {
            using var nep17 = new Nep17Tracker(store, limit, true, system);
            using var nep11 = new Nep11Tracker(store, limit, true, system);
            ulong endTime = limit == 1 ? 2000u : 3000u;
            var expected = limit == 1 ? new[] { $"2000/{laterIndex}" } : new[] { "3000/0", $"2000/{laterIndex}" };
            var nep17Transfers = nep17.GetNep17Transfers(address, 1000, endTime);
            var nep11Transfers = nep11.GetNep11Transfers(address, 1000, endTime);
            foreach (var side in new[] { "sent", "received" })
            {
                CollectionAssert.AreEqual(expected, JsonEntries((JArray)nep17Transfers[side]!), $"NEP-17 {side}");
                CollectionAssert.AreEqual(expected, JsonEntries((JArray)nep11Transfers[side]!), $"NEP-11 {side}");
            }
        }
    }

    [TestMethod]
    public void TransferRpcPreservesKeyOrderOfSelectedNotifications()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(1);
        var asset = Address(3);
        foreach (var (timestamp, index) in new (ulong, uint)[] { (1000, 0), (2000, 255), (2000, 256), (2000, 257), (3000, 0) })
        {
            foreach (byte prefix in new byte[] { 0xe9, 0xea })
                PutTransfer(store, prefix, new Nep17TransferKey(user, timestamp, asset, index));
            foreach (byte prefix in new byte[] { 0xf9, 0xfa })
                PutTransfer(store, prefix, new Nep11TransferKey(user, timestamp, asset, new byte[] { 1 }, index));
        }

        var address = new Address(user, system.Settings.AddressVersion);
        using var nep17 = new Nep17Tracker(store, 3, true, system);
        using var nep11 = new Nep11Tracker(store, 3, true, system);
        var nep17Transfers = nep17.GetNep17Transfers(address, 1000, 3000);
        var nep11Transfers = nep11.GetNep11Transfers(address, 1000, 3000);
        var expected = new[] { "3000/0", "2000/256", "2000/257" };
        foreach (var side in new[] { "sent", "received" })
        {
            CollectionAssert.AreEqual(expected, JsonEntries((JArray)nep17Transfers[side]!), $"NEP-17 {side}");
            CollectionAssert.AreEqual(expected, JsonEntries((JArray)nep11Transfers[side]!), $"NEP-11 {side}");
        }
    }

    private static void PutTransfer(IStore store, byte prefix, ISerializable key, uint blockIndex = 1)
    {
        var value = new TokenTransfer { UserScriptHash = Address(4), BlockIndex = blockIndex, TxHash = UInt256.Zero, Amount = 1 };
        store.Put(new byte[] { prefix }.Concat(key.ToArray()).ToArray(), value.ToArray());
    }

    private static ulong[] JsonTimestamps(JArray transfers) =>
        transfers.Select(t => (ulong)t!["timestamp"]!.AsNumber()).ToArray();

    private static string[] JsonEntries(JArray transfers) =>
        transfers.Select(t => $"{t!["timestamp"]!.AsNumber()}/{t["transfernotifyindex"]!.AsNumber()}").ToArray();

    private static UInt160 Address(byte value) =>
        new(Enumerable.Repeat(value, UInt160.Length).ToArray());

    private static NeoSystem CreateSystem()
    {
        var settings = ProtocolSettings.Default with
        {
            StandbyCommittee = System.Collections.Immutable.ImmutableArray.Create(Neo.Cryptography.ECC.ECCurve.Secp256r1.G),
            ValidatorsCount = 1,
        };
        return new NeoSystem(settings, new MemoryProvider());
    }

    private sealed class MemoryProvider : IStoreProvider
    {
        public string Name => "TransferResultLimitTest";

        public IStore GetStore(string? path) => new MemoryStore();
    }
}
