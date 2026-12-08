// Copyright (C) 2015-2026 The Neo Project.
//
// UT_TrackerBase.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Json;
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.RpcServer.Model;
using Neo.Plugins.Trackers;
using Neo.Plugins.Trackers.NEP_11;
using Neo.Plugins.Trackers.NEP_17;
using Neo.SmartContract;
using Neo.VM.Types;
using Neo.Wallets;
using System.Numerics;
using Array = Neo.VM.Types.Array;

namespace Neo.Plugins.TokensTracker.Tests;

[TestClass]
public class UT_TrackerBase
{
    [TestMethod]
    public void TransferRecordsRejectMalformedNotifications()
    {
        Assert.IsNull(Parser.Parse(new Array()));
        Assert.IsNull(Parser.Parse(State(new Integer(1), Bytes(20), new Integer(1))));
        Assert.IsNull(Parser.Parse(State(Bytes(20), new Integer(1), new Integer(1))));
        Assert.IsNull(Parser.Parse(State(Bytes(20), Bytes(20), new Array())));
        Assert.IsNull(Parser.Parse(State(Bytes(32), Bytes(20), new Integer(1))));
        Assert.IsNull(Parser.Parse(State(Bytes(20), Bytes(32), new Integer(1))));
        Assert.IsNull(Parser.Parse(State(StackItem.Null, StackItem.Null, new Integer(1))));
    }

    [TestMethod]
    public void TransferRecordsRejectUnsupportedPayloadShapes()
    {
        var extraItem = State(Bytes(20), Bytes(20), new Integer(1));
        extraItem.Add(new ByteString(new byte[] { 1 }));
        extraItem.Add(new ByteString(new byte[] { 2 }));
        Assert.IsNull(Parser.Parse(extraItem));

        var invalidTokenId = State(Bytes(20), Bytes(20), new Integer(1));
        invalidTokenId.Add(new Integer(1));
        Assert.IsNull(Parser.Parse(invalidTokenId));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(63)]
    [DataRow(64)]
    public void TransferRecordsAcceptTokenIdsWithinTheStorageKeyLimit(int size)
    {
        var token = Enumerable.Repeat((byte)0x5a, size).ToArray();
        var state = State(Bytes(20), Bytes(20), new Integer(7));
        state.Add(new ByteString(token));

        var record = Parser.Parse(state);

        Assert.IsNotNull(record);
        CollectionAssert.AreEqual(token, record.tokenId);
    }

    [TestMethod]
    public void TransferRecordsRejectTokenIdsAboveTheStorageKeyLimit()
    {
        var state = State(Bytes(20), Bytes(20), new Integer(7));
        state.Add(new ByteString(new byte[ApplicationEngine.MaxStorageKeySize + 1]));

        Assert.IsNull(Parser.Parse(state));
    }

    [TestMethod]
    public void StorageHelpersRoundTripAndDeleteTransfers()
    {
        using var store = new MemoryStore();
        using var tracker = new FakeTracker(store, null);
        var user = Address(1);
        var key = new Nep17TransferKey(user, 5, Address(2), 1);
        var value = new TokenTransfer
        {
            UserScriptHash = user,
            BlockIndex = 9,
            TxHash = UInt256.Zero,
            Amount = 42,
        };

        tracker.ResetBatch();
        tracker.PutRecord(0xea, key, value);
        tracker.Commit();

        var stored = tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 0, ulong.MaxValue).ToArray();
        Assert.HasCount(1, stored);
        Assert.IsTrue(key.Equals(stored[0].key));
        Assert.AreEqual(new BigInteger(42), stored[0].val.Amount);
        Assert.AreEqual(9u, stored[0].val.BlockIndex);

        Assert.IsEmpty(tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, Address(3), 0, ulong.MaxValue));

        tracker.ResetBatch();
        tracker.DeleteRecord(0xea, key);
        tracker.Commit();

        Assert.IsEmpty(tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 0, ulong.MaxValue));
    }

    [TestMethod]
    public void TransferQueriesIncludeTheEndTimestamp()
    {
        using var store = new MemoryStore();
        using var tracker = new FakeTracker(store, null);
        var user = Address(1);
        tracker.ResetBatch();
        foreach (ulong timestamp in new ulong[] { 5, 6, 7, ulong.MaxValue })
            tracker.PutRecord(0xea, new Nep17TransferKey(user, timestamp, Address(3), 0), Transfer());
        tracker.PutRecord(0xea, new Nep17TransferKey(Address(2), 6, Address(3), 0), Transfer());
        tracker.PutRecord(0xfa, new Nep11TransferKey(user, 6, Address(3), new byte[] { 1, 2, 3 }, 0), Transfer());
        tracker.Commit();

        CollectionAssert.AreEqual(new ulong[] { 6 }, Timestamps(tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 6, 6)));
        CollectionAssert.AreEqual(new ulong[] { 5, 6 }, Timestamps(tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 5, 6)));
        CollectionAssert.AreEqual(new ulong[] { 6, 7 }, Timestamps(tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 6, 7)));
        CollectionAssert.AreEqual(new ulong[] { 5, 6, 7, ulong.MaxValue },
            Timestamps(tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 0, ulong.MaxValue)));
        Assert.IsEmpty(tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 8, 9));
        Assert.HasCount(1, tracker.Query<Nep11TransferKey, TokenTransfer>(0xfa, user, 6, 6));
    }

    [TestMethod]
    public void GetNep17TransfersReturnsTransfersAtTheEndTimestamp()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(1);
        store.Put(new byte[] { 0xea }.Concat(new Nep17TransferKey(user, 1000, Address(3), 0).ToArray()).ToArray(),
            Transfer().ToArray());
        using var tracker = new Nep17Tracker(store, 100, true, system);
        var address = new Address(user, system.Settings.AddressVersion);

        Assert.HasCount(1, (JArray)tracker.GetNep17Transfers(address, 1000, 1000)["received"]!);
        Assert.HasCount(1, (JArray)tracker.GetNep17Transfers(address, 1, 1000)["received"]!);
        Assert.IsEmpty((JArray)tracker.GetNep17Transfers(address, 1, 999)["received"]!);
    }

    [TestMethod]
    public void TransferQueriesIncludeEveryKeySuffixAtTheEndTimestamp()
    {
        using var store = new MemoryStore();
        using var tracker = new FakeTracker(store, null);
        var user = Address(1);
        tracker.ResetBatch();
        tracker.PutRecord(0xea, new Nep17TransferKey(user, 5, Address(3), 0), Transfer());
        tracker.PutRecord(0xea, new Nep17TransferKey(user, 6, Address(3), 0), Transfer());
        tracker.PutRecord(0xea, new Nep17TransferKey(user, 6, Address(3), 7), Transfer());
        tracker.PutRecord(0xea, new Nep17TransferKey(user, 6, Address(0xff), 2), Transfer());
        tracker.PutRecord(0xea, new Nep17TransferKey(user, 7, Address(3), 0), Transfer());
        tracker.PutRecord(0xfa, new Nep11TransferKey(user, 6, Address(3), new byte[] { 1 }, 0), Transfer());
        tracker.PutRecord(0xfa, new Nep11TransferKey(user, 6, Address(3), new byte[] { 2, 2 }, 1), Transfer());
        tracker.PutRecord(0xfa, new Nep11TransferKey(user, 6, Address(0xff), new byte[] { 0xff, 0xff, 0xff }, 9), Transfer());
        tracker.PutRecord(0xfa, new Nep11TransferKey(user, 7, Address(3), new byte[] { 1 }, 0), Transfer());
        tracker.Commit();

        var nep17 = tracker.Query<Nep17TransferKey, TokenTransfer>(0xea, user, 5, 6).ToArray();
        CollectionAssert.AreEquivalent(new[] { "5:03:0", "6:03:0", "6:03:7", "6:ff:2" },
            nep17.Select(p => $"{p.key.TimestampMS}:{p.key.AssetScriptHash.ToArray()[0]:x2}:{p.key.BlockXferNotificationIndex}").ToArray());

        var nep11 = tracker.Query<Nep11TransferKey, TokenTransfer>(0xfa, user, 5, 6).ToArray();
        CollectionAssert.AreEquivalent(new[] { "6:03:01:0", "6:03:0202:1", "6:ff:ffffff:9" },
            nep11.Select(p => $"{p.key.TimestampMS}:{p.key.AssetScriptHash.ToArray()[0]:x2}:{p.key.Token.GetSpan().ToHexString()}:{p.key.BlockXferNotificationIndex}").ToArray());
    }

    [TestMethod]
    public void GetNep17TransfersReturnsSentAndReceivedTransfersAtTheEndTimestamp()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(1);
        foreach (byte prefix in new byte[] { 0xe9, 0xea })
        {
            PutRaw(store, prefix, new Nep17TransferKey(user, 999, Address(3), 0));
            PutRaw(store, prefix, new Nep17TransferKey(user, 1000, Address(3), 0));
            PutRaw(store, prefix, new Nep17TransferKey(user, 1000, Address(3), 5));
            PutRaw(store, prefix, new Nep17TransferKey(user, 1000, Address(0xff), 1));
            PutRaw(store, prefix, new Nep17TransferKey(user, 1001, Address(3), 0));
        }
        using var tracker = new Nep17Tracker(store, 100, true, system);
        var address = new Address(user, system.Settings.AddressVersion);

        var result = tracker.GetNep17Transfers(address, 999, 1000);
        var expected = new[]
        {
            $"999:{Address(3)}:0", $"1000:{Address(3)}:0", $"1000:{Address(3)}:5", $"1000:{Address(0xff)}:1",
        };
        foreach (var side in new[] { "sent", "received" })
            CollectionAssert.AreEquivalent(expected, Transfers((JArray)result[side]!, false), side);

        var atEnd = tracker.GetNep17Transfers(address, 1000, 1000);
        Assert.HasCount(3, (JArray)atEnd["sent"]!);
        Assert.HasCount(3, (JArray)atEnd["received"]!);
    }

    [TestMethod]
    public void GetNep11TransfersReturnsSentAndReceivedTransfersAtTheEndTimestamp()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        var user = Address(1);
        foreach (byte prefix in new byte[] { 0xf9, 0xfa })
        {
            PutRaw(store, prefix, new Nep11TransferKey(user, 999, Address(3), new byte[] { 9 }, 0));
            PutRaw(store, prefix, new Nep11TransferKey(user, 1000, Address(3), new byte[] { 1 }, 0));
            PutRaw(store, prefix, new Nep11TransferKey(user, 1000, Address(3), new byte[] { 2, 2 }, 3));
            PutRaw(store, prefix, new Nep11TransferKey(user, 1000, Address(0xff), new byte[] { 0xff, 0xff, 0xff }, 1));
            PutRaw(store, prefix, new Nep11TransferKey(user, 1001, Address(3), new byte[] { 1 }, 0));
        }
        using var tracker = new Nep11Tracker(store, 100, true, system);
        var address = new Address(user, system.Settings.AddressVersion);

        var result = tracker.GetNep11Transfers(address, 999, 1000);
        var expected = new[]
        {
            $"999:{Address(3)}:0:09", $"1000:{Address(3)}:0:01", $"1000:{Address(3)}:3:0202", $"1000:{Address(0xff)}:1:ffffff",
        };
        foreach (var side in new[] { "sent", "received" })
            CollectionAssert.AreEquivalent(expected, Transfers((JArray)result[side]!, true), side);

        var atEnd = tracker.GetNep11Transfers(address, 1000, 1000);
        Assert.HasCount(3, (JArray)atEnd["sent"]!);
        Assert.HasCount(3, (JArray)atEnd["received"]!);
    }

    [TestMethod]
    public void TransferJsonReportsZeroAddressAsNull()
    {
        using var store = new MemoryStore();
        using var system = CreateSystem();
        using var tracker = new FakeTracker(store, system);
        var key = new Nep17TransferKey(Address(2), 1234, Address(3), 4);
        var value = new TokenTransfer
        {
            UserScriptHash = UInt160.Zero,
            BlockIndex = 7,
            TxHash = UInt256.Zero,
            Amount = 99,
        };

        var withoutUser = tracker.ToJsonObject(key, value);
        Assert.AreEqual(1234, withoutUser["timestamp"]!.AsNumber());
        Assert.AreEqual(Address(3).ToString(), withoutUser["assethash"]!.AsString());
        Assert.IsNull(withoutUser["transferaddress"]?.AsString());
        Assert.AreEqual("99", withoutUser["amount"]!.AsString());
        Assert.AreEqual(7, withoutUser["blockindex"]!.AsNumber());
        Assert.AreEqual(4, withoutUser["transfernotifyindex"]!.AsNumber());
        Assert.AreEqual(UInt256.Zero.ToString(), withoutUser["txhash"]!.AsString());

        value.UserScriptHash = Address(5);
        var withUser = tracker.ToJsonObject(key, value);
        Assert.AreEqual(Address(5).ToAddress(system.Settings.AddressVersion), withUser["transferaddress"]!.AsString());
    }

    private static TokenTransfer Transfer()
    {
        return new TokenTransfer { UserScriptHash = Address(4), BlockIndex = 1, TxHash = UInt256.Zero, Amount = 1 };
    }

    private static void PutRaw(MemoryStore store, byte prefix, TokenTransferKey key)
    {
        store.Put(new[] { prefix }.Concat(key.ToArray()).ToArray(), Transfer().ToArray());
    }

    private static string[] Transfers(JArray transfers, bool withTokenId)
    {
        return transfers.Select(t => $"{t!["timestamp"]!.AsNumber()}:{t["assethash"]!.AsString()}:{t["transfernotifyindex"]!.AsNumber()}"
            + (withTokenId ? $":{t["tokenid"]!.AsString()}" : "")).ToArray();
    }

    private static ulong[] Timestamps<TKey>(IEnumerable<(TKey key, TokenTransfer val)> transfers) where TKey : TokenTransferKey
    {
        return transfers.Select(p => p.key.TimestampMS).ToArray();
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

    private static Array State(StackItem from, StackItem to, StackItem amount)
    {
        return new Array { from, to, amount };
    }

    private static ByteString Bytes(int length)
    {
        return new ByteString(Enumerable.Repeat((byte)0x11, length).ToArray());
    }

    private static UInt160 Address(byte value)
    {
        return new(Enumerable.Repeat(value, UInt160.Length).ToArray());
    }

    private sealed class Parser() : TrackerBase(null!, 0, false, null!)
    {
        public static TransferRecord? Parse(Array state) => GetTransferRecord(UInt160.Zero, state);

        public override string TrackName => "Parser";

        public override void OnPersist(NeoSystem system, Block block, DataCache snapshot,
            IReadOnlyList<Blockchain.ApplicationExecuted> executions) => throw new NotSupportedException();
    }

    private sealed class FakeTracker(IStore store, NeoSystem? system) : TrackerBase(store, 100, true, system!)
    {
        public override string TrackName => nameof(FakeTracker);

        public void PutRecord<TKey, TValue>(byte prefix, TKey key, TValue value)
            where TKey : Neo.IO.ISerializable, new()
            where TValue : class, Neo.IO.ISerializable, new() => Put(prefix, key, value);

        public void DeleteRecord<TKey>(byte prefix, TKey key)
            where TKey : Neo.IO.ISerializable, new() => Delete(prefix, key);

        public IEnumerable<(TKey key, TValue val)> Query<TKey, TValue>(byte prefix, UInt160 user, ulong start, ulong end)
            where TKey : Neo.IO.ISerializable, new()
            where TValue : class, Neo.IO.ISerializable, new() => QueryTransfers<TKey, TValue>(prefix, user, start, end);

        public JObject ToJsonObject(TokenTransferKey key, TokenTransfer value) => ToJson(key, value);

        public override void OnPersist(NeoSystem system, Block block, DataCache snapshot,
            IReadOnlyList<Blockchain.ApplicationExecuted> executions) => throw new NotSupportedException();
    }

    private sealed class MemoryProvider : IStoreProvider
    {
        public string Name => "TokensTrackerBaseTest";

        public IStore GetStore(string? path) => new MemoryStore();
    }
}
