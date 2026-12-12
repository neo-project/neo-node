// Copyright (C) 2015-2026 The Neo Project.
//
// UT_MainService_Tools.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable

using Neo.Extensions;
using Neo.SmartContract;
using Neo.VM;

namespace Neo.CLI.Tests;

[TestClass]
public class UT_MainService_Tools
{
    private static string Parse(string value)
    {
        var service = new MainService();
        TestUtils.TrySetField(service, "_neoSystem", TestBlockchain.GetSystem());

        var prevOut = Console.Out;
        using var sw = new StringWriter();
        Console.SetOut(sw);
        try
        {
            TestUtils.InvokeNonPublic(service, "OnParseCommand", value);
        }
        finally
        {
            Console.SetOut(prevOut);
        }
        return sw.ToString();
    }

    [TestMethod]
    [DataRow("SGVsbG8gV29ybGQh", "Hello World!")] // not a .nef, longer than the magic
    [DataRow("QOIB", "123456")] // not a .nef, shorter than the magic
    public void TestOnParseCommand_Base64ThatIsNotNef(string value, string expected)
    {
        var output = Parse(value);
        Assert.Contains(expected, output);
        Assert.DoesNotContain("Base64 .nef file Analysis", output);
    }

    [TestMethod]
    public void TestOnParseCommand_NefWithInvalidChecksum()
    {
        var nef = new NefFile
        {
            Compiler = "test",
            Source = string.Empty,
            Tokens = [],
            Script = new byte[] { (byte)OpCode.PUSH1, (byte)OpCode.RET },
        };
        nef.CheckSum = NefFile.ComputeChecksum(nef) + 1;

        var output = Parse(Convert.ToBase64String(nef.ToArray()));
        Assert.Contains("Base64 .nef file Analysis", output);
        Assert.Contains("# Warning: Invalid .nef file checksum", output);
        Assert.Contains("PUSH1", output);
    }
}
