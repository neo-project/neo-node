// Copyright (C) 2015-2026 The Neo Project.
//
// UT_TransferQueries.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Json;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.RpcServer.Model;
using Neo.Plugins.Trackers;
using Neo.Plugins.Trackers.NEP_11;
using Neo.Plugins.Trackers.NEP_17;
using Neo.VM.Types;

namespace Neo.Plugins.TokensTracker.Tests;

[TestClass]
public class UT_TransferQueries
{
    private static readonly UInt160 User = Hash(1);
    private static readonly UInt160 Asset = Hash(3);

    [TestMethod]
    public void GetNep17TransfersReturnsTheNewestTransfersWhenLimited()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        foreach (var (timestamp, index) in new (ulong, uint)[] { (1000, 0), (2000, 0), (3000, 0), (3000, 1) })
        {
            Put(store, 0xe9, new Nep17TransferKey(User, timestamp, Asset, index));
            Put(store, 0xea, new Nep17TransferKey(User, timestamp, Asset, index));
        }
        using var tracker = new Nep17Tracker(store, 3, true, system);

        var json = tracker.GetNep17Transfers(new Address(User, system.Settings.AddressVersion), 1, 4000);

        foreach (var name in new[] { "sent", "received" })
        {
            var transfers = (JArray)json[name]!;
            CollectionAssert.AreEqual(new[] { "3000/0", "3000/1", "2000/0" }, Entries(transfers), name);
        }
    }

    [TestMethod]
    public void GetNep11TransfersReturnsTheNewestTransfersWhenLimited()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var token = new ByteString(new byte[] { 1, 2, 3 });
        foreach (ulong timestamp in new ulong[] { 1000, 2000, 3000 })
        {
            Put(store, 0xf9, new Nep11TransferKey(User, timestamp, Asset, token, 0));
            Put(store, 0xfa, new Nep11TransferKey(User, timestamp, Asset, token, 0));
        }
        using var tracker = new Nep11Tracker(store, 2, true, system);

        var json = tracker.GetNep11Transfers(new Address(User, system.Settings.AddressVersion), 1, 4000);

        foreach (var name in new[] { "sent", "received" })
        {
            var transfers = (JArray)json[name]!;
            CollectionAssert.AreEqual(new[] { "3000/0", "2000/0" }, Entries(transfers), name);
        }
    }

    private static void Put(MemoryStore store, byte prefix, TokenTransferKey key)
    {
        var value = new TokenTransfer { UserScriptHash = Hash(4), BlockIndex = 1, TxHash = UInt256.Zero, Amount = 1 };
        store.Put(new[] { prefix }.Concat(key.ToArray()).ToArray(), value.ToArray());
    }

    private static string[] Entries(JArray transfers)
    {
        return transfers.Select(t => $"{t!["timestamp"]!.AsNumber()}/{t["transfernotifyindex"]!.AsNumber()}").ToArray();
    }

    private static UInt160 Hash(byte value)
    {
        return new(Enumerable.Repeat(value, UInt160.Length).ToArray());
    }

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
        public string Name => "TokensTrackerQueryTest";

        public IStore GetStore(string? path) => new MemoryStore();
    }
}
