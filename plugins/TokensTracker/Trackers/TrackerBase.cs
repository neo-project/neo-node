// Copyright (C) 2015-2026 The Neo Project.
//
// TrackerBase.cs file belongs to the neo project and is free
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
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.SmartContract;
using Neo.VM.Types;
using Neo.Wallets;
using System.Buffers.Binary;
using System.Numerics;
using Array = Neo.VM.Types.Array;

namespace Neo.Plugins.Trackers;

record TransferRecord(UInt160 asset, UInt160 from, UInt160 to, byte[]? tokenId, BigInteger amount);

abstract class TrackerBase : IDisposable
{
    protected bool _shouldTrackHistory;
    protected uint _maxResults;
    protected IStore _db;
    private IStoreSnapshot? _levelDbSnapshot;
    protected NeoSystem _neoSystem;
    public abstract string TrackName { get; }

    protected TrackerBase(IStore db, uint maxResult, bool shouldTrackHistory, NeoSystem neoSystem)
    {
        _db = db;
        _maxResults = maxResult;
        _shouldTrackHistory = shouldTrackHistory;
        _neoSystem = neoSystem;
    }

    public abstract void OnPersist(NeoSystem system, Block block, DataCache snapshot, IReadOnlyList<Blockchain.ApplicationExecuted> applicationExecutedList);

    public void ResetBatch()
    {
        _levelDbSnapshot?.Dispose();
        _levelDbSnapshot = _db.GetSnapshot();
    }

    public void Commit()
    {
        _levelDbSnapshot?.Commit();
    }

    public IEnumerable<(TKey key, TValue val)> QueryTransfers<TKey, TValue>(byte dbPrefix, UInt160 userScriptHash, ulong startTime, ulong endTime)
            where TKey : ISerializable, new()
            where TValue : class, ISerializable, new()
    {
        var prefix = new[] { dbPrefix }.Concat(userScriptHash.ToArray()).ToArray();
        byte[] startTimeBytes, endTimeBytes;
        if (BitConverter.IsLittleEndian)
        {
            startTimeBytes = BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(startTime));
            endTimeBytes = BitConverter.GetBytes(BinaryPrimitives.ReverseEndianness(endTime));
        }
        else
        {
            startTimeBytes = BitConverter.GetBytes(startTime);
            endTimeBytes = BitConverter.GetBytes(endTime);
        }
        var transferPairs = _db.FindRange<TKey, TValue>(prefix.Concat(startTimeBytes).ToArray(), prefix.Concat(endTimeBytes).ToArray());
        return transferPairs;
    }

    public IEnumerable<(TKey key, TValue val)> QueryTransfersDescending<TKey, TValue>(byte dbPrefix, UInt160 userScriptHash, ulong startTime, ulong endTime, uint maxResults)
            where TKey : TokenTransferKey, new()
            where TValue : class, ISerializable, new()
    {
        if (startTime > endTime || maxResults == 0) yield break;

        var endKey = new byte[1 + UInt160.Length + sizeof(ulong)];
        endKey[0] = dbPrefix;
        userScriptHash.ToArray().CopyTo(endKey, 1);
        BinaryPrimitives.WriteUInt64BigEndian(endKey.AsSpan(1 + UInt160.Length), endTime);

        var startKey = (byte[])endKey.Clone();
        BinaryPrimitives.WriteUInt64BigEndian(startKey.AsSpan(1 + UInt160.Length), startTime);

        // Seek to the first key after the end timestamp, including when endTime is ulong.MaxValue.
        var upperBound = (byte[])endKey.Clone();
        var index = upperBound.Length - 1;
        while (index >= 0 && upperBound[index] == byte.MaxValue) index--;
        if (index < 0) yield break;
        upperBound[index]++;
        System.Array.Resize(ref upperBound, index + 1);

        // Backward seeking reverses keys within a timestamp. Buffer only that timestamp to restore their original order.
        var sameTimestamp = new List<(TKey key, byte[] value)>();
        PriorityQueue<(TKey key, byte[] value), (uint notificationIndex, long order)>? latest = null;
        ulong? timestamp = null;
        long order = 0;
        foreach (var (key, value) in _db.Find(upperBound, SeekDirection.Backward))
        {
            if (key.AsSpan().SequenceCompareTo(upperBound) >= 0) continue;
            if (key.AsSpan().SequenceCompareTo(startKey) < 0) break;

            var transferKey = key.AsSerializable<TKey>(1);
            if (timestamp != transferKey.TimestampMS)
            {
                if (latest is not null || (uint)sameTimestamp.Count == maxResults) break;
                for (var i = sameTimestamp.Count - 1; i >= 0; i--)
                    yield return (sameTimestamp[i].key, sameTimestamp[i].value.AsSerializable<TValue>());
                maxResults -= (uint)sameTimestamp.Count;
                sameTimestamp.Clear();
                timestamp = transferKey.TimestampMS;
            }

            // Only a partially included timestamp requires selection by notification index.
            // Keep at most the remaining number of results, with the original seek order as the tie-breaker.
            if (latest is null)
            {
                if ((uint)sameTimestamp.Count < maxResults)
                {
                    sameTimestamp.Add((transferKey, value));
                    continue;
                }

                latest = new(sameTimestamp.Select((transfer, i) => (transfer, (transfer.key.BlockXferNotificationIndex, -(long)i))));
                order = -sameTimestamp.Count;
                sameTimestamp.Clear();
            }
            latest.EnqueueDequeue((transferKey, value), (transferKey.BlockXferNotificationIndex, order--));
        }

        if (latest is not null)
        {
            foreach (var (transfer, _) in latest.UnorderedItems.OrderBy(t => t.Priority.order))
                yield return (transfer.key, transfer.value.AsSerializable<TValue>());
        }
        else
        {
            for (var i = sameTimestamp.Count - 1; i >= 0; i--)
                yield return (sameTimestamp[i].key, sameTimestamp[i].value.AsSerializable<TValue>());
        }
    }

    protected static byte[] Key(byte prefix, ISerializable key)
    {
        var buffer = new byte[key.Size + 1];
        using (MemoryStream ms = new(buffer, true))
        using (BinaryWriter writer = new(ms))
        {
            writer.Write(prefix);
            key.Serialize(writer);
        }
        return buffer;
    }

    protected void Put(byte prefix, ISerializable key, ISerializable value)
    {
        _levelDbSnapshot!.Put(Key(prefix, key), value.ToArray());
    }

    protected void Delete(byte prefix, ISerializable key)
    {
        _levelDbSnapshot!.Delete(Key(prefix, key));
    }

    protected static TransferRecord? GetTransferRecord(UInt160 asset, Array stateItems)
    {
        if (stateItems.Count < 3)
        {
            return null;
        }
        var fromItem = stateItems[0];
        var toItem = stateItems[1];
        var amountItem = stateItems[2];
        if (fromItem.NotNull() && fromItem is not ByteString)
            return null;
        if (toItem.NotNull() && toItem is not ByteString)
            return null;
        if (amountItem is not ByteString && amountItem is not Integer)
            return null;
        // Notifications can contain byte strings larger than a VM integer.
        if (amountItem is ByteString amountBytes && amountBytes.Size > Integer.MaxSize)
            return null;

        var fromBytes = fromItem.IsNull ? null : fromItem.GetSpan().ToArray();
        if (fromBytes != null && fromBytes.Length != UInt160.Length)
            return null;
        var toBytes = toItem.IsNull ? null : toItem.GetSpan().ToArray();
        if (toBytes != null && toBytes.Length != UInt160.Length)
            return null;
        if (fromBytes == null && toBytes == null)
            return null;

        var from = fromBytes == null ? UInt160.Zero : new UInt160(fromBytes);
        var to = toBytes == null ? UInt160.Zero : new UInt160(toBytes);
        return stateItems.Count switch
        {
            3 => new TransferRecord(asset, @from, to, null, amountItem.GetInteger()),
            4 when stateItems[3] is ByteString tokenId && tokenId.Size <= ApplicationEngine.MaxStorageKeySize => new TransferRecord(asset, @from, to, tokenId.Memory.ToArray(), amountItem.GetInteger()),
            _ => null
        };
    }

    protected JObject ToJson(TokenTransferKey key, TokenTransfer value)
    {
        JObject transfer = new();
        transfer["timestamp"] = key.TimestampMS;
        transfer["assethash"] = key.AssetScriptHash.ToString();
        transfer["transferaddress"] = value.UserScriptHash == UInt160.Zero ? null : value.UserScriptHash.ToAddress(_neoSystem.Settings.AddressVersion);
        transfer["amount"] = value.Amount.ToString();
        transfer["blockindex"] = value.BlockIndex;
        transfer["transfernotifyindex"] = key.BlockXferNotificationIndex;
        transfer["txhash"] = value.TxHash.ToString();
        return transfer;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing && _levelDbSnapshot != null)
        {
            // Dispose managed resources
            _levelDbSnapshot.Dispose();
            _levelDbSnapshot = null;
        }
        // Dispose unmanaged resources (if any) here.
    }

    ~TrackerBase()
    {
        Dispose(false);
    }
}
