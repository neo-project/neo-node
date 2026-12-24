// Copyright (C) 2015-2026 The Neo Project.
//
// UT_InvokeResultJsonSerializer.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Moq;
using Neo.Extensions;
using Neo.Json;
using Neo.SmartContract;
using Neo.SmartContract.Iterators;
using Neo.VM;
using Neo.VM.Types;
using VMArray = Neo.VM.Types.Array;

namespace Neo.Plugins.RpcServer.Tests;

public partial class UT_RpcServer
{
    [TestMethod]
    public void TestInvokeResultJsonSerializerPreservesPerItemLimit()
    {
        using var scriptBuilder = new ScriptBuilder();
        scriptBuilder.EmitPush(new byte[80]);
        scriptBuilder.Emit(OpCode.DUP);
        using var session = new Session(_neoSystem, scriptBuilder.ToArray(), null, null, _rpcServerSettings.MaxGasInvoke, null);

        var serializer = new InvokeResultJsonSerializer(session, 150, int.MaxValue, int.MaxValue);
        var stack = serializer.ResultStack(session.Engine.ResultStack);

        Assert.HasCount(2, stack);
        Assert.AreEqual(nameof(ByteString), stack[0]["type"].AsString());
        Assert.AreEqual(nameof(ByteString), stack[1]["type"].AsString());
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerKeepsNotificationsAndStackSeparate()
    {
        using var scriptBuilder = new ScriptBuilder();
        scriptBuilder.EmitPush(new byte[80]);
        using var session = new Session(_neoSystem, scriptBuilder.ToArray(), null, null, _rpcServerSettings.MaxGasInvoke, null);
        var notification = new NotifyEventArgs(null, UInt160.Zero, "test", new VMArray([new ByteString(new byte[40])]));

        var serializer = new InvokeResultJsonSerializer(session, 150, 150, 150);
        var notifications = serializer.Notifications([notification]);
        var stack = serializer.ResultStack(session.Engine.ResultStack);

        Assert.HasCount(1, notifications);
        Assert.AreEqual("test", notifications[0]["eventname"].AsString());
        Assert.AreEqual(nameof(ByteString), stack[0]["type"].AsString());
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerSharesBudgetAcrossNotifications()
    {
        using var scriptBuilder = new ScriptBuilder();
        scriptBuilder.Emit(OpCode.RET);
        using var session = new Session(_neoSystem, scriptBuilder.ToArray(), null, null, _rpcServerSettings.MaxGasInvoke, null);
        var notification = new NotifyEventArgs(null, UInt160.Zero, "test", new VMArray([new ByteString(new byte[40])]));

        var serializer = new InvokeResultJsonSerializer(session, 150, int.MaxValue, 150);
        var notifications = serializer.Notifications([notification, notification]);

        Assert.HasCount(2, notifications);
        Assert.AreEqual("test", notifications[0]["eventname"].AsString());
        Assert.AreEqual("error: Max size reached.", notifications[1].AsString());
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerContinuesWhenBudgetRemains()
    {
        using var scriptBuilder = new ScriptBuilder();
        scriptBuilder.EmitPush(new byte[60]);
        scriptBuilder.EmitPush(new byte[120]);
        scriptBuilder.EmitPush(1);
        using var session = new Session(_neoSystem, scriptBuilder.ToArray(), null, null, _rpcServerSettings.MaxGasInvoke, null);

        var serializer = new InvokeResultJsonSerializer(session, 150, 400, int.MaxValue);
        var stack = serializer.ResultStack(session.Engine.ResultStack);

        Assert.HasCount(3, stack);
        Assert.AreEqual(nameof(ByteString), stack[0]["type"].AsString());
        Assert.AreEqual("error: Max size reached.", stack[1].AsString());
        Assert.AreEqual(nameof(Integer), stack[2]["type"].AsString());
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerStopsAtAggregateLimits()
    {
        using var scriptBuilder = new ScriptBuilder();
        scriptBuilder.EmitPush(new byte[70_000]);
        for (var i = 0; i < 3; i++)
            scriptBuilder.Emit(OpCode.DUP);
        using var session = new Session(_neoSystem, scriptBuilder.ToArray(), null, null, _rpcServerSettings.MaxGasInvoke, null);
        var notification = new NotifyEventArgs(null, UInt160.Zero, "test", new VMArray([new ByteString(new byte[70_000])]));

        var serializer = new InvokeResultJsonSerializer(session, int.MaxValue, 102400, 102400);
        var notifications = serializer.Notifications(Enumerable.Repeat(notification, 4));
        var stack = serializer.ResultStack(session.Engine.ResultStack);

        Assert.AreEqual(VMState.HALT, session.Engine.State);
        Assert.AreEqual("test", notifications[0]["eventname"].AsString());
        Assert.HasCount(2, notifications);
        Assert.AreEqual("error: Max size reached.", notifications[notifications.Count - 1].AsString());
        Assert.AreEqual(nameof(ByteString), stack[0]["type"].AsString());
        Assert.HasCount(2, stack);
        Assert.AreEqual("error: Max size reached.", stack[stack.Count - 1].AsString());
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerStopsAfterFirstOversizedItem()
    {
        using var builder = new ScriptBuilder();
        builder.EmitPush(new byte[256]);
        builder.Emit(OpCode.DUP);
        using var session = new Session(_neoSystem, builder.ToArray(), null, null, _rpcServerSettings.MaxGasInvoke, null);
        var serializer = new InvokeResultJsonSerializer(session, 150, 150, 1);
        var stack = serializer.ResultStack(session.Engine.ResultStack);
        var notification = new NotifyEventArgs(null, UInt160.Zero, "test", new VMArray([1]));

        Assert.HasCount(1, stack);
        Assert.AreEqual("error: Max size reached.", stack[0].AsString());
        Assert.IsEmpty(serializer.Notifications([notification]));
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerHonorsLargerLimits()
    {
        using var builder = new ScriptBuilder();
        builder.EmitPush(new byte[80_000]);
        using var session = new Session(_neoSystem, builder.ToArray(), null, null, _rpcServerSettings.MaxGasInvoke, null);
        var notification = new NotifyEventArgs(null, UInt160.Zero, "test", new VMArray([new ByteString(new byte[80_000])]));
        var serializer = new InvokeResultJsonSerializer(session, 120_000, 120_000, 120_000);

        Assert.AreEqual(nameof(ByteString), serializer.ResultStack(session.Engine.ResultStack)[0]["type"].AsString());
        Assert.AreEqual("test", serializer.Notifications([notification])[0]["eventname"].AsString());
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerCountsIteratorMetadata()
    {
        using var session = new Session(_neoSystem, [(byte)OpCode.RET], null, null, _rpcServerSettings.MaxGasInvoke, null);
        var iterator = Mock.Of<IIterator>();
        session.Engine.ResultStack.Push(new InteropInterface(iterator));
        var expected = new JObject
        {
            ["type"] = nameof(InteropInterface),
            ["interface"] = nameof(IIterator),
            ["id"] = Guid.Empty.ToString()
        };
        int size = expected.ToByteArray(false).Length;

        foreach (var (perItem, aggregate) in new[] { (size - 1, size), (size, size - 1) })
        {
            var limited = new InvokeResultJsonSerializer(session, perItem, aggregate, int.MaxValue);
            Assert.AreEqual("error: Max size reached.", limited.ResultStack(session.Engine.ResultStack)[0].AsString());
            Assert.IsEmpty(session.Iterators);
        }

        var exact = new InvokeResultJsonSerializer(session, size, size, int.MaxValue);
        var result = exact.ResultStack(session.Engine.ResultStack);
        Assert.AreEqual(size, result[0].ToByteArray(false).Length);
        Assert.AreSame(iterator, session.Iterators[Guid.Parse(result[0]["id"].AsString())]);
    }

    [TestMethod]
    public void TestInvokeResultJsonSerializerCountsSeparatorsBetweenItems()
    {
        using var session = new Session(_neoSystem, [(byte)OpCode.PUSH1, (byte)OpCode.DUP], null, null, _rpcServerSettings.MaxGasInvoke, null);
        int size = ((StackItem)1).ToJson().ToByteArray(false).Length;
        var shortBudget = new InvokeResultJsonSerializer(session, size, 2 * size, int.MaxValue);
        var exact = new InvokeResultJsonSerializer(session, size, 2 * size + 1, int.MaxValue);

        var limited = shortBudget.ResultStack(session.Engine.ResultStack);
        Assert.AreEqual("error: Max size reached.", limited[1].AsString());
        var result = exact.ResultStack(session.Engine.ResultStack);
        Assert.AreEqual(nameof(Integer), result[1]["type"].AsString());
    }

    [TestMethod]
    public void TestToJsonArrayReportsFailedItemInPlace()
    {
        // Deeper than the JSON nesting limit, but a perfectly valid VM stack item.
        StackItem deep = new VMArray();
        for (var i = 0; i < 40; i++) deep = new VMArray([deep]);

        var stack = InvokeResultJsonSerializer.ToJsonArray([deep, new Integer(7)], int.MaxValue);

        Assert.HasCount(2, stack);
        Assert.StartsWith("error: ", stack[0].AsString());
        StringAssert.Contains(stack[0].AsString(), "nesting");
        Assert.AreEqual("7", stack[1]["value"].AsString());
    }
}
