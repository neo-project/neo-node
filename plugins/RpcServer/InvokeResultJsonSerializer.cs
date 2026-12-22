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
using System.Text;

namespace Neo.Plugins.RpcServer;

internal sealed class InvokeResultJsonSerializer(Session session, int maxItemSize, int maxStackSize, int maxNotificationsSize)
{
    private int remainingStackSize = Math.Min(maxStackSize, RpcServersSettings.MaxInvokeResultSize);
    private int remainingNotificationsSize = Math.Min(maxNotificationsSize, RpcServersSettings.MaxInvokeResultSize);

    public JArray Notifications(IEnumerable<NotifyEventArgs> notifications)
    {
        JArray result = [];
        foreach (var notification in notifications)
        {
            try
            {
                result.Add(new JObject
                {
                    ["eventname"] = notification.EventName,
                    ["contract"] = notification.ScriptHash.ToString(),
                    ["state"] = ToJson(notification.State, ref remainingNotificationsSize)
                });
            }
            catch (Exception ex)
            {
                if (!AddError(result, ex, ref remainingNotificationsSize))
                    break;
            }
        }
        return result;
    }

    public JArray ResultStack(EvaluationStack stack)
    {
        JArray result = [];
        foreach (var item in stack)
        {
            try
            {
                result.Add(ToJson(item, ref remainingStackSize));
            }
            catch (Exception ex)
            {
                if (!AddError(result, ex, ref remainingStackSize))
                    break;
            }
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

    private static bool AddError(JArray result, Exception exception, ref int remainingSize)
    {
        var error = "error: " + exception.Message;
        result.Add(error);
        // Include the JSON quotes and a potential array delimiter in the aggregate budget.
        var errorSize = Encoding.UTF8.GetByteCount(error) + 3L;
        remainingSize = remainingSize <= errorSize ? 0 : remainingSize - (int)errorSize;
        return remainingSize > 0;
    }

    private JObject ToJson(StackItem item, ref int remainingSize)
    {
        if (remainingSize <= 0)
            throw new InvalidOperationException("Max size reached.");

        // Only commit the aggregate budget after a successful serialization.
        var itemBudget = Math.Min(maxItemSize, remainingSize);
        var available = itemBudget;
        var json = item.ToJson(null, ref available);
        remainingSize -= itemBudget - available;
        if (item is InteropInterface interopInterface && interopInterface.GetInterface<object>() is IIterator iterator)
        {
            Guid id = Guid.NewGuid();
            session.Iterators.Add(id, iterator);
            json["interface"] = nameof(IIterator);
            json["id"] = id.ToString();
        }
        return json;
    }
}
