// Copyright (C) 2015-2027 The Neo Project.
//
// UT_RpcModels.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Moq;
using Neo.Json;
using Neo.Network.RPC.Models;
using Neo.SmartContract;
using Neo.VM;
using Neo.VM.Types;
using System.Globalization;
using VMArray = Neo.VM.Types.Array;

namespace Neo.Network.RPC.Tests;

[TestClass()]
public class UT_RpcModels
{
    RpcClient rpc;
    Mock<HttpMessageHandler> handlerMock;

    [TestInitialize]
    public void TestSetup()
    {
        handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);

        // use real http client with mocked handler here
        var httpClient = new HttpClient(handlerMock.Object);
        rpc = new RpcClient(httpClient, new Uri("http://seed1.neo.org:10331"), null);
    }

    [TestMethod()]
    public void TestRpcAccount()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.ImportPrivKeyAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcAccount.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
    }

    [TestMethod()]
    public void TestRpcApplicationLog()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetApplicationLogAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcApplicationLog.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
    }

    [TestMethod()]
    public void TestRpcBlock()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetBlockAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcBlock.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
    }

    [TestMethod()]
    public void TestRpcBlockHeader()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetBlockHeaderAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcBlockHeader.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
    }

    [TestMethod()]
    public void TestGetContractState()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetContractStateAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcContractState.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());

        var nef = RpcNefFile.FromJson((JObject)json["nef"]);
        Assert.AreEqual(json["nef"].ToString(), nef.ToJson().ToString());
    }

    [TestMethod()]
    public void TestRpcInvokeResult()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.InvokeFunctionAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcInvokeResult.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
    }

    private static JObject CreateIteratorResult() => (JObject)JToken.Parse("""
        {
            "script": "", "state": "HALT", "gasconsumed": "0",
            "session": "911b6d84-ae10-4da5-8eac-a3cbca8b8940",
            "stack": [
                { "type": "InteropInterface", "interface": "IIterator", "id": "ff2ccb25-6bd8-4737-97d7-fbd4201ff239" },
                { "type": "Integer", "value": "42" }
            ]
        }
        """);

    [TestMethod()]
    public void TestRpcInvokeResultPreservesSession()
    {
        var json = CreateIteratorResult();
        var result = RpcInvokeResult.FromJson(json);
        Assert.AreEqual(json["session"].GetString(), result.Session);

        var restored = RpcInvokeResult.FromJson(result.ToJson());
        Assert.AreEqual(result.Session, restored.Session);
    }

    [TestMethod()]
    public void TestRpcInvokeResultPreservesIterator()
    {
        var json = CreateIteratorResult();
        var result = RpcInvokeResult.FromJson(json);
        var id = json["stack"][0]["id"].GetString();
        Assert.AreEqual(id, result.Stack[0].GetIteratorId());

        var serialized = result.ToJson();
        var stack = RpcInvokeResult.FromJson(serialized).Stack;
        Assert.HasCount(2, stack);
        Assert.IsInstanceOfType<InteropInterface>(stack[0]);
        Assert.IsInstanceOfType<Integer>(stack[1]);
        Assert.AreEqual(42, (int)stack[1].GetInteger());
        Assert.AreEqual(id, stack[0].GetIteratorId());
        Assert.AreEqual("IIterator", serialized["stack"][0]["interface"]?.GetString());
    }

    [TestMethod()]
    public void TestRpcInvokeResultOmitsMissingSession()
    {
        var result = RpcInvokeResult.FromJson((JObject)JToken.Parse("""
            { "script": "", "state": "FAULT", "gasconsumed": "0", "exception": "failure", "stack": [] }
            """));
        Assert.IsNull(result.Session);
        var json = result.ToJson();
        Assert.IsFalse(json.ContainsProperty("session"));
        Assert.AreEqual("FAULT", json["state"].GetString());
        Assert.AreEqual("failure", json["exception"].GetString());

        result.Session = "";
        Assert.IsFalse(result.ToJson().ContainsProperty("session"));
    }

    [TestMethod()]
    public void TestRpcInvokeResultPreservesOrdinaryInteropInterface()
    {
        var result = new RpcInvokeResult { Script = "", Stack = [new InteropInterface(new object())] };
        var entry = (JObject)result.ToJson()["stack"][0];
        Assert.AreEqual("InteropInterface", entry["type"].GetString());
        Assert.IsFalse(entry.ContainsProperty("interface"));
        Assert.IsFalse(entry.ContainsProperty("id"));
    }

    [TestMethod()]
    public void TestRpcInvokeResultReportsUnserializableItem()
    {
        // Deeper than the JSON nesting limit, but a perfectly valid VM stack item.
        StackItem deep = new VMArray();
        for (var i = 0; i < 40; i++) deep = new VMArray([deep]);

        var result = new RpcInvokeResult
        {
            Script = "",
            State = VMState.HALT,
            GasConsumed = 1,
            Stack = [deep, new Integer(7)],
        };

        var json = result.ToJson();
        var stack = (JArray)json["stack"];
        Assert.HasCount(2, stack);
        Assert.StartsWith("error: ", stack[0].AsString());
        StringAssert.Contains(stack[0].AsString(), "nesting");
        Assert.AreEqual("7", stack[1]["value"].AsString());

        // One unserializable item must not discard the whole stack.
        var parsed = RpcInvokeResult.FromJson(json);
        Assert.HasCount(2, parsed.Stack);
        Assert.AreEqual(7, (long)parsed.Stack[1].GetInteger());
    }

    [TestMethod()]
    public void TestStackItemFromJsonKeepsPositionOfUnserializableEntry()
    {
        var json = (JObject)JToken.Parse("""{"type":"Array","value":[{"type":"Integer","value":"1"},"error: Max size reached."]}""");
        var item = (VMArray)Utility.StackItemFromJson(json);
        Assert.AreEqual(2, item.Count);
        Assert.AreEqual(1, (long)item[0].GetInteger());
        // The serialization error reported by the node is kept as the item's value.
        Assert.AreEqual(StackItemType.ByteString, item[1].Type);
        Assert.AreEqual("error: Max size reached.", item[1].GetString());
    }

    [TestMethod()]
    public void TestStackItemFromJsonUsesInvariantCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NegativeSign = "~";
            CultureInfo.CurrentCulture = culture;

            var json = new JObject { ["type"] = "Integer", ["value"] = "-42" };
            var item = Utility.StackItemFromJson(json);
            Assert.AreEqual(-42, (long)item.GetInteger());
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [TestMethod()]
    public void TestRpcMethodToken()
    {
        var json = """{"hash":"0x0e1b9bfaa44e60311f6f3c96cfcd6d12c2fc3add","method":"test","paramcount":1,"hasreturnvalue":true,"callflags":"All"}""";
        var item = RpcMethodToken.FromJson((JObject)JToken.Parse(json));
        Assert.AreEqual("0x0e1b9bfaa44e60311f6f3c96cfcd6d12c2fc3add", item.Hash.ToString());
        Assert.AreEqual("test", item.Method);
        Assert.AreEqual(1, item.ParametersCount);
        Assert.IsTrue(item.HasReturnValue);
        Assert.AreEqual(CallFlags.All, item.CallFlags);
        Assert.AreEqual(json, item.ToJson().ToString());
    }

    [TestMethod()]
    public void TestRpcNep17Balances()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetNep17BalancesAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcNep17Balances.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
    }

    [TestMethod()]
    public void TestRpcNep17Transfers()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetNep17TransfersAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcNep17Transfers.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
    }

    [TestMethod()]
    public void TestRpcFindStorage()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.FindStorageAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcFindStorage.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
        Assert.IsFalse(item.Truncated);
        Assert.AreEqual("AAED", item.Next);
        Assert.AreEqual(2, item.Results.Count);
    }

    [TestMethod()]
    public void TestRpcFindStorage_WithId()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.FindStorageAsync) + "_with_id", StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcFindStorage.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
        Assert.IsTrue(item.Truncated);
        Assert.AreEqual("AAEC", item.Next);
        Assert.AreEqual(1, item.Results.Count);
        Assert.AreEqual("AAEC", item.Results[0].Key);
        Assert.AreEqual("AQID", item.Results[0].Value);
    }

    [TestMethod()]
    public void TestRpcCandidate()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetCandidatesAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = ((JArray)json).Select(p => RpcCandidate.FromJson((JObject)p));
        Assert.AreEqual(json.ToString(), ((JArray)item.Select(p => p.ToJson()).ToArray()).ToString());
    }

    [TestMethod()]
    public void TestRpcNep11Balances()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetNep11BalancesAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcNep11Balances.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
        Assert.AreEqual("TestNFT", item.Balances[0].Name);
        Assert.AreEqual(2, item.Balances[0].Tokens.Count);
    }

    [TestMethod()]
    public void TestRpcNep11Transfers()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetNep11TransfersAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcNep11Transfers.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
        Assert.AreEqual("010203", item.Sent[0].TokenId);

        json = TestUtils.RpcTestCases
            .Find(p => p.Name == (nameof(RpcClient.GetNep11TransfersAsync).ToLower() + "_with_null_transferaddress"))
            .Response
            .Result;
        item = RpcNep11Transfers.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
        Assert.IsNull(item.Sent[0].UserScriptHash);
    }

    [TestMethod()]
    public void TestRpcPeers()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetPeersAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcPeers.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
    }

    [TestMethod()]
    public void TestRpcPlugin()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.ListPluginsAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = ((JArray)json).Select(p => RpcPlugin.FromJson((JObject)p));
        Assert.AreEqual(json.ToString(), ((JArray)item.Select(p => p.ToJson()).ToArray()).ToString());
    }

    [TestMethod()]
    public void TestRpcRawMemPool()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetRawMempoolBothAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcRawMemPool.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
    }

    [TestMethod()]
    public void TestRpcTransaction()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetRawTransactionAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcTransaction.FromJson((JObject)json, rpc.protocolSettings);
        Assert.AreEqual(json.ToString(), item.ToJson(rpc.protocolSettings).ToString());
    }

    [TestMethod()]
    public void TestRpcTransferOut()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.SendManyAsync), StringComparison.CurrentCultureIgnoreCase)).Request.Params[1];
        var item = ((JArray)json).Select(p => RpcTransferOut.FromJson((JObject)p, rpc.protocolSettings));
        Assert.AreEqual(json.ToString(), ((JArray)item.Select(p => p.ToJson(rpc.protocolSettings)).ToArray()).ToString());
    }

    [TestMethod()]
    public void TestRpcValidateAddressResult()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.ValidateAddressAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcValidateAddressResult.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
    }

    [TestMethod()]
    public void TestRpcValidator()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetNextBlockValidatorsAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = ((JArray)json).Select(p => RpcValidator.FromJson((JObject)p));
        Assert.AreEqual(json.ToString(), ((JArray)item.Select(p => p.ToJson()).ToArray()).ToString());
    }

    [TestMethod()]
    public void TestRpcVersion()
    {
        var json = TestUtils.RpcTestCases
            .Find(p => p.Name.Equals(nameof(RpcClient.GetVersionAsync), StringComparison.CurrentCultureIgnoreCase))
            .Response
            .Result;
        var item = RpcVersion.FromJson((JObject)json);
        Assert.AreEqual(json.ToString(), item.ToJson().ToString());
    }

    [TestMethod]
    public void TestRpcStack()
    {
        var stack = new RpcStack()
        {
            Type = "Boolean",
            Value = true,
        };

        var expectedJsonString = "{\"type\":\"Boolean\",\"value\":true}";
        var actualJsonString = stack.ToJson().ToString();

        Assert.AreEqual(expectedJsonString, actualJsonString);
    }

    [TestMethod]
    public void TestRpcResponseWithResult()
    {
        var response = new RpcResponse()
        {
            Id = 1,
            JsonRpc = "2.0",
            Result = true,
        };

        var json = response.ToJson();

        Assert.IsTrue(json.ContainsProperty("id"));
        Assert.IsTrue(json.ContainsProperty("jsonrpc"));
        Assert.IsTrue(json.ContainsProperty("result"));
        Assert.IsFalse(json.ContainsProperty("error"));
    }

    [TestMethod]
    public void TestRpcResponseWithNullResult()
    {
        var response = new RpcResponse()
        {
            Id = 1,
            JsonRpc = "2.0",
            Result = null,
        };

        var json = response.ToJson();

        Assert.IsTrue(json.ContainsProperty("id"));
        Assert.IsTrue(json.ContainsProperty("jsonrpc"));
        Assert.IsTrue(json.ContainsProperty("result"));
        Assert.IsFalse(json.ContainsProperty("error"));
    }

    [TestMethod]
    public void TestRpcResponseWithError()
    {
        var response = new RpcResponse()
        {
            Id = 1,
            JsonRpc = "2.0",
            Error = new RpcResponseError() { Code = -32601, Message = "Method not found" },
            Result = true,
        };

        var json = response.ToJson();

        Assert.IsTrue(json.ContainsProperty("id"));
        Assert.IsTrue(json.ContainsProperty("jsonrpc"));
        Assert.IsTrue(json.ContainsProperty("error"));
        Assert.IsFalse(json.ContainsProperty("result"));
    }
}
