// Copyright (C) 2015-2026 The Neo Project.
//
// UT_CommandServiceBase.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

namespace Neo.ConsoleService.Tests;

[TestClass]
public class UT_CommandServiceBase
{
    private class TestConsoleService : ConsoleServiceBase
    {
        public override string ServiceName => "TestService";
        public bool _asyncTestCalled = false;
        public bool _longCommandCalled = false;

        // Test method with various parameter types
        [ConsoleCommand("test", Category = "Test Commands")]
        public void TestMethod(string strParam, uint intParam, bool boolParam, string optionalParam = "default") { }

        // Test method with enum parameter
        [ConsoleCommand("testenum", Category = "Test Commands")]
        public void TestEnumMethod(TestEnum enumParam) { }

        [ConsoleCommand("testenumrest", Category = "Test Commands")]
        public void TestEnumThenString(TestEnum enumParam, string rest) { }

        [ConsoleCommand("testversion", Category = "Test Commands")]
        public Version TestMethodVersion() { return new Version("1.0.0"); }

        [ConsoleCommand("testambiguous", Category = "Test Commands")]
        public void TestAmbiguousFirst() { }

        [ConsoleCommand("testambiguous", Category = "Test Commands")]
        public void TestAmbiguousSecond() { }

        [ConsoleCommand("testcrash", Category = "Test Commands")]
        public void TestCrashMethod(uint number) { }

        [ConsoleCommand("testasync", Category = "Test Commands")]
        public async Task TestAsyncCommand()
        {
            await Task.Delay(100);
            _asyncTestCalled = true;
        }

        [ConsoleCommand("prefix", Category = "Test Commands")]
        public void PrefixCommand(uint number) { }

        [ConsoleCommand("prefix child", Category = "Test Commands")]
        public void PrefixChildCommand()
        {
            _longCommandCalled = true;
        }

        public enum TestEnum { Value1, Value2, Value3 }
    }

    [TestMethod]
    public void TestParseIndicatorArguments()
    {
        var service = new TestConsoleService();
        var method = typeof(TestConsoleService).GetMethod("TestMethod");

        // Test case 1: Basic indicator arguments
        var args1 = "test --strParam hello --intParam 42 --boolParam".Tokenize();
        Assert.HasCount(11, args1);
        Assert.AreEqual("test", args1[0].Value);
        Assert.AreEqual("--strParam", args1[2].Value);
        Assert.AreEqual("hello", args1[4].Value);
        Assert.AreEqual("--intParam", args1[6].Value);
        Assert.AreEqual("42", args1[8].Value);
        Assert.AreEqual("--boolParam", args1[10].Value);

        var result1 = service.ParseIndicatorArguments(method, args1[1..]);
        Assert.HasCount(4, result1);
        Assert.AreEqual("hello", result1[0]);
        Assert.AreEqual(42u, result1[1]);
        Assert.IsTrue((bool?)result1[2]);
        Assert.AreEqual("default", result1[3]); // Default value

        // Test case 2: Boolean parameter without value
        var args2 = "test --boolParam".Tokenize();
        Assert.ThrowsExactly<ArgumentException>(() => service.ParseIndicatorArguments(method, args2[1..]));

        // Test case 3: Enum parameter
        var enumMethod = typeof(TestConsoleService).GetMethod("TestEnumMethod");
        var args3 = "testenum --enumParam Value2".Tokenize();
        var result3 = service.ParseIndicatorArguments(enumMethod, args3[1..]);
        Assert.HasCount(1, result3);
        Assert.AreEqual(TestConsoleService.TestEnum.Value2, result3[0]);

        // Test case 4: Unknown parameter should throw exception
        var args4 = "test --unknownParam value".Tokenize();
        Assert.ThrowsExactly<ArgumentException>(() => service.ParseIndicatorArguments(method, args4[1..]));

        // Test case 5: Missing value for non-boolean parameter should throw exception
        var args5 = "test --strParam".Tokenize();
        Assert.ThrowsExactly<ArgumentException>(() => service.ParseIndicatorArguments(method, args5[1..]));
    }

    [TestMethod]
    public void TestParseSequentialArguments()
    {
        var service = new TestConsoleService();
        var method = typeof(TestConsoleService).GetMethod("TestMethod");

        // Test case 1: All parameters provided
        var args1 = "test hello 42 true custom".Tokenize();
        var result1 = service.ParseSequentialArguments(method, args1[1..]);
        Assert.HasCount(4, result1);
        Assert.AreEqual("hello", result1[0]);
        Assert.AreEqual(42u, result1[1]);
        Assert.IsTrue((bool?)result1[2]);
        Assert.AreEqual("custom", result1[3]);

        // Test case 2: Some parameters with default values
        var args2 = "test hello 42 true".Tokenize();
        var result2 = service.ParseSequentialArguments(method, args2[1..]);
        Assert.HasCount(4, result2);
        Assert.AreEqual("hello", result2[0]);
        Assert.AreEqual(42u, result2[1]);
        Assert.IsTrue((bool?)result2[2]);
        Assert.AreEqual("default", result2[3]); // optionalParam default value

        // Test case 3: Enum parameter
        var enumMethod = typeof(TestConsoleService).GetMethod("TestEnumMethod");
        var args3 = "testenum Value1".Tokenize();
        var result3 = service.ParseSequentialArguments(enumMethod, args3[1..].Trim());
        Assert.HasCount(1, result3);
        Assert.AreEqual(TestConsoleService.TestEnum.Value1, result3[0]);

        // Sequential enum must consume the token so later args parse.
        var enumRestMethod = typeof(TestConsoleService).GetMethod("TestEnumThenString");
        var argsEnumRest = "testenumrest Value2 leftover".Tokenize();
        var resultEnumRest = service.ParseSequentialArguments(enumRestMethod, argsEnumRest[1..].Trim());
        Assert.HasCount(2, resultEnumRest);
        Assert.AreEqual(TestConsoleService.TestEnum.Value2, resultEnumRest[0]);
        Assert.AreEqual("leftover", resultEnumRest[1]);

        // Test case 4: Missing required parameter should throw exception
        var args4 = "test hello".Tokenize();
        Assert.ThrowsExactly<ArgumentException>(() => service.ParseSequentialArguments(method, args4[1..].Trim()));

        // Test case 5: Empty arguments should use all default values
        var args5 = new List<CommandToken>();
        Assert.ThrowsExactly<ArgumentException>(() => service.ParseSequentialArguments(method, args5.Trim()));
    }

    [TestMethod]
    [DataRow("\"hello world\"", "hello world")]
    [DataRow("'hello world'", "hello world")]
    [DataRow(@"`C:\my wallets\wallet.json`", @"C:\my wallets\wallet.json")]
    [DataRow("\"\"", "")]
    [DataRow("hello world", "hello world")]
    public void TestParseSequentialTrailingString(string input, string expected)
    {
        var service = new TestConsoleService();
        var method = typeof(TestConsoleService).GetMethod("TestEnumThenString");

        var result = service.ParseSequentialArguments(method, $"testenumrest Value2 {input}".Tokenize()[1..].Trim());
        Assert.HasCount(2, result);
        Assert.AreEqual(TestConsoleService.TestEnum.Value2, result[0]);
        Assert.AreEqual(expected, result[1]);
    }

    [TestMethod]
    [DataRow("true", true)]
    [DataRow("1", true)]
    [DataRow("yes", true)]
    [DataRow("y", true)]
    [DataRow("false", false)]
    [DataRow("0", false)]
    [DataRow("no", false)]
    [DataRow("n", false)]
    public void TestParseBoolValues(string input, bool expected)
    {
        var service = new TestConsoleService();
        var method = typeof(TestConsoleService).GetMethod("TestMethod");

        var sequential = service.ParseSequentialArguments(method, $"test hello 42 {input}".Tokenize()[1..].Trim());
        Assert.AreEqual(expected, sequential[2]);

        var indicator = service.ParseIndicatorArguments(method, $"test --strParam hello --intParam 42 --boolParam {input}".Tokenize()[1..]);
        Assert.AreEqual(expected, indicator[2]);
    }

    [TestMethod]
    public void TestOnCommand()
    {
        var service = new TestConsoleService();
        service.RegisterCommand(service, "TestConsoleService");

        // Test case 1: Missing command
        var resultEmptyCommand = service.OnCommand("");
        Assert.IsTrue(resultEmptyCommand);

        // Test case 2: White space command
        var resultWhiteSpaceCommand = service.OnCommand(" ");
        Assert.IsTrue(resultWhiteSpaceCommand);

        // Test case 3: Not exist command
        var resultNotExistCommand = service.OnCommand("notexist");
        Assert.IsFalse(resultNotExistCommand);

        // Test case 4: Exists command test
        var resultTestCommand = service.OnCommand("testversion");
        Assert.IsTrue(resultTestCommand);

        // Test case 5: Exists command with quote
        var resultTestCommandWithQuote = service.OnCommand("testversion --noargs");
        Assert.IsTrue(resultTestCommandWithQuote);

        // Test case 6: Ambiguous command tst
        var ex = Assert.ThrowsExactly<ArgumentException>(() => service.OnCommand("testambiguous"));
        Assert.Contains("Ambiguous calls for", ex.Message);

        // Test case 7: Help test
        var resultTestHelp = service.OnCommand("testcrash notANumber");
        Assert.IsTrue(resultTestHelp);

        // Test case 8: Test Task
        var resultTestTaskAsync = service.OnCommand("testasync");
        Assert.IsTrue(resultTestTaskAsync);
        Assert.IsTrue(service._asyncTestCalled);
    }

    [TestMethod]
    public void TestOnCommandPrefersLongestMatchWithoutShortCommandError()
    {
        var service = new TestConsoleService();
        service.RegisterCommand(service, "TestConsoleService");

        var originalOut = Console.Out;
        using var outputWriter = new StringWriter();
        Console.SetOut(outputWriter);

        try
        {
            var result = service.OnCommand("prefix child");
            Assert.IsTrue(result);
            Assert.IsTrue(service._longCommandCalled);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.AreEqual(string.Empty, outputWriter.ToString());
    }
}
