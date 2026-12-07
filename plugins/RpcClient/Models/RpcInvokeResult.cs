// Copyright (C) 2015-2026 The Neo Project.
//
// RpcInvokeResult.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Json;
using Neo.VM;
using Neo.VM.Types;

namespace Neo.Network.RPC.Models;

public class RpcInvokeResult
{
    public string Script { get; set; }

    public VMState State { get; set; }

    public long GasConsumed { get; set; }

    public StackItem[] Stack { get; set; }

    public string Tx { get; set; }

    public string Exception { get; set; }

    public string Session { get; set; }

    public JObject ToJson()
    {
        var json = new JObject()
        {
            ["script"] = Script,
            ["state"] = State,
            ["gasconsumed"] = GasConsumed.ToString()
        };

        if (!string.IsNullOrEmpty(Exception))
            json["exception"] = Exception;

        // Report each item that cannot be serialized in place, so one bad item does not
        // hide the rest of the stack nor replace it with a misleading reason.
        var stack = new JArray();
        foreach (var item in Stack)
        {
            try
            {
                stack.Add(item.ToJson());
            }
            catch (Exception ex)
            {
                stack.Add("error: " + ex.Message);
            }
        }
        json["stack"] = stack;

        if (!string.IsNullOrEmpty(Tx)) json["tx"] = Tx;
        return json;
    }

    public static RpcInvokeResult FromJson(JObject json)
    {
        var invokeScriptResult = new RpcInvokeResult()
        {
            Script = json["script"].AsString(),
            State = json["state"].GetEnum<VMState>(),
            GasConsumed = long.Parse(json["gasconsumed"].AsString()),
            Exception = json["exception"]?.AsString(),
            Session = json["session"]?.AsString()
        };
        invokeScriptResult.Stack = json["stack"] is JArray stack
            ? [.. stack.Select(Utility.StackItemFromJson)]
            : [];
        invokeScriptResult.Tx = json["tx"]?.AsString();
        return invokeScriptResult;
    }
}

public class RpcStack
{
    public string Type { get; set; }

    public JToken Value { get; set; }

    public JObject ToJson() => new() { ["type"] = Type, ["value"] = Value };

    public static RpcStack FromJson(JObject json)
    {
        return new RpcStack
        {
            Type = json["type"].AsString(),
            Value = json["value"]
        };
    }
}
