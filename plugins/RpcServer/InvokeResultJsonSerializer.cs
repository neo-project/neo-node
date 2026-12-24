// Copyright (C) 2015-2026 The Neo Project.
//
// InvokeResultJsonSerializer.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Json;
using Neo.SmartContract;
using Neo.SmartContract.Iterators;
using Neo.VM;
using Neo.VM.Types;

namespace Neo.Plugins.RpcServer;

internal sealed class InvokeResultJsonSerializer(Session session, int maxItemSize, int maxStackSize, int maxNotificationsSize)
{
    private int remainingStackSize = maxStackSize;
    private int remainingNotificationsSize = maxNotificationsSize;

    public JArray Notifications(IEnumerable<NotifyEventArgs> notifications)
    {
        JArray result = [];
        foreach (var notification in notifications)
        {
            var state = SerializeItem(notification.State, result.Count, ref remainingNotificationsSize);
            if (state is JObject)
            {
                result.Add(new JObject
                {
                    ["eventname"] = notification.EventName,
                    ["contract"] = notification.ScriptHash.ToString(),
                    ["state"] = state
                });
            }
            else if (state is not null)
                result.Add(state);
            if (remainingNotificationsSize <= 0)
                break;
        }
        return result;
    }

    public JArray ResultStack(EvaluationStack stack)
    {
        JArray result = [];
        foreach (var item in stack)
        {
            var value = SerializeItem(item, result.Count, ref remainingStackSize);
            if (value is not null)
                result.Add(value);
            if (remainingStackSize <= 0)
                break;
        }
        return result;
    }

    /// <summary>
    /// Converts stack items to JSON one by one, so an item that cannot be serialized is reported
    /// in place with the real reason instead of failing the whole response.
    /// </summary>
    /// <param name="items">The stack items to convert.</param>
    /// <param name="maxItemSize">The maximum JSON size allowed for a single item.</param>
    /// <returns>A JSON array where an unserializable item is replaced by an error message.</returns>
    public static JArray ToJsonArray(IEnumerable<StackItem> items, int maxItemSize)
    {
        JArray result = [];
        foreach (var item in items)
        {
            try
            {
                result.Add(item.ToJson(maxItemSize));
            }
            catch (Exception ex)
            {
                result.Add("error: " + ex.Message);
            }
        }
        return result;
    }

    private JToken? SerializeItem(StackItem item, int count, ref int remainingSize)
    {
        if (remainingSize <= 0)
            return null;

        int separatorSize = count > 0 ? 1 : 0;
        var itemBudget = Math.Min(maxItemSize, remainingSize - separatorSize);
        var available = itemBudget;
        try
        {
            var json = item.ToJson(null, ref available);
            if (item is InteropInterface interopInterface && interopInterface.GetInterface<object>() is IIterator iterator)
            {
                Guid id = Guid.NewGuid();
                json["interface"] = nameof(IIterator);
                json["id"] = id.ToString();
                // ToJson only counted the type. Register the iterator only if its full descriptor fits.
                available = itemBudget - json.ToByteArray(false).Length;
                if (available < 0)
                    throw new InvalidOperationException("Max size reached.");
                session.Iterators.Add(id, iterator);
            }
            remainingSize -= itemBudget - available + separatorSize;
            return json;
        }
        catch (Exception ex)
        {
            JToken error = "error: " + ex.Message;
            var errorSize = error.ToByteArray(false).Length + separatorSize;
            if (errorSize > remainingSize)
            {
                remainingSize = 0;
                return null;
            }

            // Stop on aggregate overflow. A per-item failure can still leave room for later items.
            remainingSize = (long)itemBudget - available + separatorSize > remainingSize ? 0 : remainingSize - errorSize;
            return error;
        }
    }
}
