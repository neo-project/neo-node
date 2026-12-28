// Copyright (C) 2015-2026 The Neo Project.
//
// UT_OracleDnsProtocol.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Neo.Network.P2P.Payloads;
using Neo.Plugins.OracleService.Protocols;
using Neo.VM;
using Neo.VM.Types;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VmArray = Neo.VM.Types.Array;
using VmStruct = Neo.VM.Types.Struct;

namespace Neo.Plugins.OracleService.Tests;

[TestClass]
public class UT_OracleDnsProtocol
{
    [TestInitialize]
    public void Setup()
    {
        LoadSettings();
    }

    private static VmStruct DeserializeEnvelope(byte[]? payload)
    {
        Assert.IsNotNull(payload);
        StackItem item = Neo.SmartContract.BinarySerializer.Deserialize(payload!, ExecutionEngineLimits.Default with
        {
            MaxItemSize = (uint)OracleResponse.MaxResultSize
        });

        Assert.IsInstanceOfType<VmStruct>(item);
        return (VmStruct)item;
    }

    private static (string Name, string Type, VmArray Answers) ParseEnvelope(byte[]? payload)
    {
        VmStruct envelope = DeserializeEnvelope(payload);
        Assert.AreEqual(3, envelope.Count);
        Assert.IsInstanceOfType<VmArray>(envelope[2]);
        return (envelope[0].GetString()!, envelope[1].GetString()!, (VmArray)envelope[2]);
    }

    private static VmStruct ParseAnswer(StackItem item)
    {
        Assert.IsInstanceOfType<VmStruct>(item);
        VmStruct answer = (VmStruct)item;
        Assert.AreEqual(4, answer.Count);
        return answer;
    }

    [TestMethod]
    public void BuildQueryName_ParsesDnsUri()
    {
        var uri = new Uri("dns:simon.example.org?TYPE=TXT");
        string name = OracleDnsProtocol.BuildQueryName(uri);
        Assert.AreEqual("simon.example.org", name);
    }

    [TestMethod]
    public void BuildQueryName_RespectsAuthoritySyntax()
    {
        var uri = new Uri("dns://resolver.example/ftp.example.org?TYPE=TXT");
        string name = OracleDnsProtocol.BuildQueryName(uri);
        Assert.AreEqual("ftp.example.org", name);
    }

    [TestMethod]
    public void BuildQueryName_ThrowsWithoutDnsName()
    {
        var uri = new Uri("dns://resolver.example/");
        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildQueryName(uri));
    }

    [TestMethod]
    public void BuildQueryName_RejectsPathSegments()
    {
        var uri = new Uri("dns:example.com/extra");
        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildQueryName(uri));
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsUnsupportedClass()
    {
        using var protocol = new OracleDnsProtocol(new StubHandler(_ => throw new InvalidOperationException("Should not send when class is invalid")));
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com?CLASS=CH"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "class");
    }

    [TestMethod]
    public async Task ProcessAsync_AllowsClassIn()
    {
        byte[] dnsResponse = BuildDnsResponse("example.com", 16, 120, Encoding.ASCII.GetBytes("\x05hello"));
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("application/dns-message", request.Content!.Headers.ContentType!.MediaType);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(dnsResponse)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
                }
            };
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?CLASS=IN;TYPE=TXT"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual("TXT", answer0[1].GetString());
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsStackItemEnvelope()
    {
        byte[] dnsResponse = BuildDnsResponse("example.com", 16, 120, Encoding.ASCII.GetBytes("\x05hello"));
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });

        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=TXT"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        Assert.IsNotNull(payload);

        var (name, type, answers) = ParseEnvelope(payload);
        Assert.AreEqual("example.com", name);
        Assert.AreEqual("TXT", type);
        Assert.AreEqual(1, answers.Count);

        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual("example.com", answer0[0].GetString());
        Assert.AreEqual("TXT", answer0[1].GetString());
        Assert.AreEqual(0, (int)answer0[2].GetInteger());
        Assert.AreEqual("\"hello\"", answer0[3].GetString());
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsTooLargeForOversizedResponse()
    {
        // Create a response that will exceed MaxResultSize when serialized.
        // Generate many TXT records to make the final result payload too large.
        List<byte> response = new();

        // Header (12 bytes)
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.AddRange(new byte[] { 0x81, 0x80 }); // Flags
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT: 1
        const int answerCount = 32;
        response.AddRange(new byte[] { 0x00, 0x20 }); // ANCOUNT: 32 answers
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT: 0

        // Question section
        EncodeDnsName(response, "big.example.com");
        response.AddRange(new byte[] { 0x00, 0x10 }); // TYPE TXT
        response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN

        // Add many answer records with large TXT data to exceed OracleResponse.MaxResultSize.
        string largeText = new('A', 4000);
        byte[] txtRdata = BuildTxtRdata(largeText);
        for (int i = 0; i < answerCount; i++)
        {
            EncodeDnsName(response, "big.example.com");
            response.AddRange(new byte[] { 0x00, 0x10 }); // TYPE TXT
            response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN
            response.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x3C }); // TTL: 60
            response.Add((byte)(txtRdata.Length >> 8));
            response.Add((byte)(txtRdata.Length & 0xFF));
            response.AddRange(txtRdata);
        }

        byte[] dnsResponse = [.. response];

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:big.example.com?TYPE=TXT"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.ResponseTooLarge, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsTooLargeWhenSerializedEnvelopeExceedsMaxResultSize()
    {
        // Build a raw DNS response under 64 KiB (52 TLSA records x 1000 B RDATA = 52,653 B)
        // whose base64-formatted StackItem envelope exceeds OracleResponse.MaxResultSize.
        List<byte> response = new();
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.AddRange(new byte[] { 0x81, 0x80 }); // Flags
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT: 1
        const ushort answerCount = 52;
        response.Add((byte)(answerCount >> 8));
        response.Add((byte)(answerCount & 0xFF)); // ANCOUNT: 52
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT: 0

        EncodeDnsName(response, "big.example");
        response.AddRange(new byte[] { 0x00, 0x34 }); // TYPE TLSA (52)
        response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN

        byte[] rdata = new byte[1000];
        for (int i = 0; i < answerCount; i++)
        {
            System.Array.Fill(rdata, (byte)i);
            response.AddRange(new byte[] { 0xC0, 0x0C }); // Compression pointer to question name
            response.AddRange(new byte[] { 0x00, 0x34 }); // TYPE TLSA (52)
            response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN
            response.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x3C }); // TTL: 60
            response.Add((byte)(rdata.Length >> 8));
            response.Add((byte)(rdata.Length & 0xFF));
            response.AddRange(rdata);
        }

        byte[] dnsResponse = [.. response];
        Assert.IsLessThanOrEqualTo(OracleResponse.MaxResultSize, dnsResponse.Length);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:big.example?TYPE=TLSA"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.ResponseTooLarge, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsTooLargeWhenAnswerCountExceedsMaxStackSize()
    {
        // Build a raw DNS response under 64 KiB with 500 A records (~8 KB raw).
        // Serializing 4 + 5 * 500 = 2504 items exceeds ExecutionEngineLimits.Default.MaxStackSize (2048).
        List<byte> response = new();
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.AddRange(new byte[] { 0x81, 0x80 }); // Flags
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT: 1
        const ushort answerCount = 500;
        response.Add((byte)(answerCount >> 8));
        response.Add((byte)(answerCount & 0xFF)); // ANCOUNT: 500
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT: 0

        EncodeDnsName(response, "many.example.com");
        response.AddRange(new byte[] { 0x00, 0x01 }); // TYPE A
        response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN

        for (int i = 0; i < answerCount; i++)
        {
            response.AddRange(new byte[] { 0xC0, 0x0C }); // Compression pointer to question name
            response.AddRange(new byte[] { 0x00, 0x01 }); // TYPE A
            response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN
            response.AddRange(new byte[] { 0x00, 0x00, 0x00, 0x3C }); // TTL: 60
            response.AddRange(new byte[] { 0x00, 0x04 }); // RDLENGTH: 4
            response.AddRange(new byte[] { 10, 0, (byte)(i >> 8), (byte)(i & 0xFF) });
        }

        byte[] dnsResponse = [.. response];
        Assert.IsLessThanOrEqualTo(OracleResponse.MaxResultSize, dnsResponse.Length);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:many.example.com?TYPE=A"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.ResponseTooLarge, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsNotFoundForNxDomain()
    {
        // Build NXDOMAIN response (RCODE = 3)
        byte[] dnsResponse = BuildDnsResponseWithRcode("example.com", 1, 3);
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(dnsResponse)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
                }
            };
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.NotFound, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_OmitsCertificateWhenNotRequested()
    {
        byte[] txtRdata = BuildTxtRdata("hello");
        byte[] dnsResponse = BuildDnsResponse("plain.example.com", 16, 120, txtRdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:plain.example.com?TYPE=TXT"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        Assert.AreEqual(1, answers.Count);
        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual("plain.example.com", answer0[0].GetString());
        Assert.AreEqual("TXT", answer0[1].GetString());
    }

    [TestMethod]
    public async Task ProcessAsync_ParsesDkimTxtRecord()
    {
        const string dkimData = "k=rsa; p=MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAp1+6V9wVDqveufqdpypuXn7Z1xXHrp236UMtO4Zwzp1KimG1HjMATkUMlzUxr87hcPLZ9eczsQnUnxE27XGr0C+MEY0S8NxVkg4CSkiUbSSjMBDuNIQP5CKEM5Qn2ATqNnS/xPbbGr3HdWu3UwG+329xNXO/SuKD5d/mswHxZ34rnOG0r8QwMCKaRZ3eLaxhUJW6QcgO5Kb/6VQwWi4KFOeFHrgb3R04QLbTjaCj1eO0MJdHj7FVGHvXZHzVvzJeY9q24apqYh6gMPkTFogyXv3gZH/BqhGlymM4T/6QAEyy6AdZkGouVp21Hb+Jseb3CidRubc4QZAlWTMwVzKhI6+wIDAQAB";
        byte[] txtRdata = BuildTxtRdata(dkimData);
        byte[] dnsResponse = BuildDnsResponse("1alhai._domainkey.icloud.com", 16, 299, txtRdata);

        var handler = new StubHandler(request =>
        {
            Assert.IsTrue(request.Headers.Accept.Any(h => h.MediaType == "application/dns-message"));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(dnsResponse)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
                }
            };
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:1alhai._domainkey.icloud.com?TYPE=TXT"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.Success, code);
        var (name, type, answers) = ParseEnvelope(payload);
        Assert.AreEqual("1alhai._domainkey.icloud.com", name);
        Assert.AreEqual("TXT", type);
        Assert.AreEqual(1, answers.Count);
        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual("TXT", answer0[1].GetString());
        StringAssert.Contains(answer0[3].GetString(), "k=rsa");
    }

    [TestMethod]
    [DataRow(0x80)]
    [DataRow(0xff)]
    public async Task ProcessAsync_RejectsInvalidUtf8InTxtChunk(int octet)
    {
        var response = BuildDnsResponse("example.com", 16, 30, [1, (byte)octet]);
        var (code, payload) = await QueryAsync("dns:example.com?TYPE=TXT", response);

        Assert.AreEqual(OracleResponseCode.Error, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_PreservesEncodedReplacementCharacterInTxtChunk()
    {
        var response = BuildDnsResponse("example.com", 16, 30, [3, 0xef, 0xbf, 0xbd]);
        var (code, payload) = await QueryAsync("dns:example.com?TYPE=TXT", response);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        Assert.AreEqual("\"\ufffd\"", ParseAnswer(answers[0])[3].GetString());
    }

    [TestMethod]
    public async Task ProcessAsync_EscapesQuotesAndBackslashesInTxtChunksUnambiguously()
    {
        (string[] Chunks, string Expected)[] cases =
        [
            (["red\" \"blue"], "\"red\\\" \\\"blue\""),
            (["red", "blue"], "\"red\" \"blue\""),
            (["redblue"], "\"redblue\""),
            (["a\\b"], "\"a\\\\b\""),
            (["a\\\"b"], "\"a\\\\\\\"b\""),
            (["a\\", "b"], "\"a\\\\\" \"b\""),
            ([""], "\"\""),
            (["", ""], "\"\" \"\""),
        ];

        HashSet<string> serializedPayloads = new(StringComparer.Ordinal);
        HashSet<string> formattedValues = new(StringComparer.Ordinal);

        foreach (var (chunks, expected) in cases)
        {
            byte[] txtRdata = BuildTxtRdataChunks(chunks);
            byte[] dnsResponse = BuildDnsResponse("txt.example.com", 16, 120, txtRdata);
            var (code, payload) = await QueryAsync("dns:txt.example.com?TYPE=TXT", dnsResponse);

            Assert.AreEqual(OracleResponseCode.Success, code);
            Assert.IsNotNull(payload);
            Assert.IsTrue(serializedPayloads.Add(Convert.ToHexString(payload!)), $"Serialized payload collided for chunks: {string.Join(" | ", chunks)}");

            var (_, _, answers) = ParseEnvelope(payload);
            Assert.AreEqual(1, answers.Count);
            string formatted = ParseAnswer(answers[0])[3].GetString()!;
            Assert.AreEqual(expected, formatted);
            Assert.IsTrue(formattedValues.Add(formatted), $"Formatted TXT collided: {formatted}");
            CollectionAssert.AreEqual(chunks, DecodeTxtChunks(formatted));
        }
    }

    private static byte[] BuildTxtRdataChunks(params string[] chunks)
    {
        List<byte> rdata = new();
        foreach (string chunk in chunks)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(chunk);
            Assert.IsLessThanOrEqualTo(255, bytes.Length);
            rdata.Add((byte)bytes.Length);
            rdata.AddRange(bytes);
        }
        return [.. rdata];
    }

    private static string[] DecodeTxtChunks(string formatted)
    {
        List<string> chunks = new();
        int i = 0;
        while (i < formatted.Length)
        {
            if (chunks.Count > 0)
            {
                Assert.AreEqual(' ', formatted[i], "Expected space separator between TXT chunks.");
                i++;
            }

            Assert.AreEqual('"', formatted[i], "Expected opening quote for TXT chunk.");
            i++;
            StringBuilder current = new();
            bool closed = false;
            while (i < formatted.Length)
            {
                char c = formatted[i++];
                if (c == '\\')
                {
                    Assert.IsLessThan(formatted.Length, i, "Unexpected trailing escape.");
                    char escaped = formatted[i++];
                    Assert.IsTrue(escaped is '\\' or '"', $"Unexpected escape sequence: \\{escaped}");
                    current.Append(escaped);
                }
                else if (c == '"')
                {
                    closed = true;
                    break;
                }
                else
                {
                    current.Append(c);
                }
            }

            Assert.IsTrue(closed, "Unterminated quoted TXT chunk.");
            chunks.Add(current.ToString());
        }

        return [.. chunks];
    }

    [TestMethod]
    public void BuildDnsQuery_CreatesValidWireFormat()
    {
        byte[] query = OracleDnsProtocol.BuildDnsQuery("example.com", 16);

        // Verify header - query should have at least 12 bytes for header
        Assert.IsGreaterThanOrEqualTo(12, query.Length, $"Query length {query.Length} should be >= 12");

        // Flags should be 0x0100 (standard query, recursion desired)
        Assert.AreEqual(0x01, query[2]);
        Assert.AreEqual(0x00, query[3]);

        // QDCOUNT should be 1
        Assert.AreEqual(0x00, query[4]);
        Assert.AreEqual(0x01, query[5]);

        // Verify question section contains the domain name
        // After header (12 bytes), we should have: 7example3com0 (encoded name)
        Assert.AreEqual(7, query[12]); // length of "example"
        Assert.AreEqual((byte)'e', query[13]);
        Assert.AreEqual((byte)'x', query[14]);
    }

    #region DNS Wire Format Tests

    [TestMethod]
    public void BuildDnsQuery_EncodesSubdomainsCorrectly()
    {
        byte[] query = OracleDnsProtocol.BuildDnsQuery("sub.domain.example.com", 1);

        // Verify the encoded name: 3sub6domain7example3com0
        int offset = 12; // After header
        Assert.AreEqual(3, query[offset]); // "sub" length
        Assert.AreEqual((byte)'s', query[offset + 1]);
        Assert.AreEqual(6, query[offset + 4]); // "domain" length
        Assert.AreEqual(7, query[offset + 11]); // "example" length
        Assert.AreEqual(3, query[offset + 19]); // "com" length
    }

    [TestMethod]
    public void BuildDnsQuery_HandlesTrailingDot()
    {
        byte[] query1 = OracleDnsProtocol.BuildDnsQuery("example.com", 1);
        byte[] query2 = OracleDnsProtocol.BuildDnsQuery("example.com.", 1);

        // Both should produce the same encoded name (compare first 2 bytes which are random ID, then rest should match)
        Assert.HasCount(query1.Length, query2);
        CollectionAssert.AreEqual(query1[2..], query2[2..]);
    }

    [TestMethod]
    public void BuildDnsQuery_AllowsMaximumLengthWireName()
    {
        string maxName = $"{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 61)}";
        byte[] query = OracleDnsProtocol.BuildDnsQuery(maxName, 1);

        Assert.HasCount(12 + 255 + 4, query);
    }

    [TestMethod]
    public void BuildDnsQuery_RejectsOverlongWireName()
    {
        string tooLongName = $"{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 63)}";

        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildDnsQuery(tooLongName, 1));
    }

    [TestMethod]
    public void BuildDnsQuery_RejectsEmptyLabels()
    {
        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildDnsQuery("example..com", 1));
    }

    [TestMethod]
    public void BuildDnsQuery_SetsCorrectRecordType()
    {
        // Test A record (type 1)
        byte[] queryA = OracleDnsProtocol.BuildDnsQuery("example.com", 1);
        int typeOffset = 12 + 13; // header + encoded name length for "example.com"
        Assert.AreEqual(0x00, queryA[typeOffset]);
        Assert.AreEqual(0x01, queryA[typeOffset + 1]);

        // Test AAAA record (type 28)
        byte[] queryAAAA = OracleDnsProtocol.BuildDnsQuery("example.com", 28);
        Assert.AreEqual(0x00, queryAAAA[typeOffset]);
        Assert.AreEqual(0x1C, queryAAAA[typeOffset + 1]);

        // Test TXT record (type 16)
        byte[] queryTXT = OracleDnsProtocol.BuildDnsQuery("example.com", 16);
        Assert.AreEqual(0x00, queryTXT[typeOffset]);
        Assert.AreEqual(0x10, queryTXT[typeOffset + 1]);
    }

    #endregion

    #region A Record Tests

    [TestMethod]
    public async Task ProcessAsync_ParsesARecord()
    {
        // A record: 192.168.1.1
        byte[] rdata = [192, 168, 1, 1];
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 300, rdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, type, answers) = ParseEnvelope(payload);
        Assert.AreEqual("A", type);
        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual("192.168.1.1", answer0[3].GetString());
    }

    [TestMethod]
    public async Task ProcessAsync_DefaultsToARecord()
    {
        byte[] rdata = [10, 0, 0, 1];
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 300, rdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        // No TYPE specified - should default to A
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, type, _) = ParseEnvelope(payload);
        Assert.AreEqual("A", type);
    }

    #endregion

    #region AAAA Record Tests

    [TestMethod]
    public async Task ProcessAsync_ParsesAAAARecord()
    {
        // AAAA record: 2001:db8::1
        byte[] rdata = [0x20, 0x01, 0x0d, 0xb8, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01];
        byte[] dnsResponse = BuildDnsResponse("example.com", 28, 300, rdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=AAAA"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, type, answers) = ParseEnvelope(payload);
        Assert.AreEqual("AAAA", type);
        VmStruct answer0 = ParseAnswer(answers[0]);
        string ipv6 = answer0[3].GetString()!;
        Assert.IsTrue(ipv6.Contains("2001:db8", StringComparison.OrdinalIgnoreCase));
    }

    #endregion

    #region CERT Record Tests

    [TestMethod]
    public async Task ProcessAsync_PreservesCertRdata()
    {
        // CERT RDATA: type(2) + keyTag(2) + algorithm(1) + certificate bytes
        byte[] certBytes = Encoding.ASCII.GetBytes("cert-payload");
        List<byte> certRdata = new();
        certRdata.AddRange(new byte[] { 0x00, 0x01 }); // PKIX type
        certRdata.AddRange(new byte[] { 0x00, 0x00 }); // key tag
        certRdata.Add(0x00); // algorithm
        certRdata.AddRange(certBytes);

        byte[] dnsResponse = BuildDnsResponse("cert.example.com", 37, 60, [.. certRdata]);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:cert.example.com?TYPE=CERT"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual("CERT", answer0[1].GetString());
        string data = answer0[3].GetString()!;
        StringAssert.Contains(data, Convert.ToBase64String(certBytes));
    }

    #endregion

    #region DNS Name Compression Tests

    private static async Task<(OracleResponseCode, byte[]?)> QueryAsync(string uri, byte[] response)
    {
        using var protocol = new OracleDnsProtocol(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(response)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        }));
        return await protocol.ProcessAsync(new Uri(uri), CancellationToken.None);
    }

    [TestMethod]
    public async Task ProcessAsync_ExpandsCnameInAddressLookup()
    {
        // The CNAME target points to the second label of the question at offset 16.
        byte[] alias = BuildDnsResponse("www.example.com", 5, 30, [0xc0, 16]);
        alias[7] = 2; // Two answers
        alias[30] = 1; // QTYPE A
        byte[] address = [0xc0, 16, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4];
        var (code, payload) = await QueryAsync("dns:www.example.com", [.. alias, .. address]);
        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        Assert.AreEqual(2, answers.Count);
        Assert.AreEqual("1.2.3.4", ParseAnswer(answers[0])[3].GetString());
        Assert.AreEqual("CNAME", ParseAnswer(answers[1])[1].GetString());
        Assert.AreEqual(Convert.ToBase64String("\u0007example\u0003com\0"u8), ParseAnswer(answers[1])[3].GetString());
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(1, 3)]
    [DataRow(1, 5)]
    [DataRow(16, 0)]
    [DataRow(28, 0)]
    [DataRow(28, 15)]
    [DataRow(28, 17)]
    [DataRow(37, 0)]
    [DataRow(37, 4)]
    public async Task ProcessAsync_RejectsInvalidRDataLength(int type, int length)
    {
        var response = BuildDnsResponse("example.com", (ushort)type, 30, new byte[length]);
        var (code, payload) = await QueryAsync($"dns:example.com?TYPE={type}", response);

        Assert.AreEqual(OracleResponseCode.Error, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsNonInternetAnswerClass()
    {
        var response = BuildDnsResponse("example.com", 1, 30, [1, 2, 3, 4], answerClass: 3);
        var (code, _) = await QueryAsync("dns:example.com", response);
        Assert.AreEqual(OracleResponseCode.Error, code);
    }

    [TestMethod]
    [DataRow(2)]  // NS
    [DataRow(5)]  // CNAME
    [DataRow(6)]  // SOA
    [DataRow(12)] // PTR
    [DataRow(15)] // MX
    [DataRow(33)] // SRV
    public async Task ProcessAsync_CanonicalizesNamesInRdata(int recordType)
    {
        byte[] prefix = recordType switch { 15 => [0, 10], 33 => [0, 1, 0, 2, 0, 3], _ => [] };
        byte[] compressed = [.. prefix, 3, (byte)'W', (byte)'W', (byte)'W', 0xc0, 12];
        List<byte> expanded = [.. prefix];
        EncodeDnsName(expanded, "www.example.com");
        if (recordType == 6)
        {
            byte[] numbers = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();
            compressed = [.. compressed, 0xc0, 12, .. numbers];
            EncodeDnsName(expanded, "example.com");
            expanded.AddRange(numbers);
        }

        var (code, payload) = await QueryAsync($"dns:EXAMPLE.com?TYPE={recordType}",
            BuildDnsResponse("Example.COM", (ushort)recordType, 30, compressed));
        var (secondCode, secondPayload) = await QueryAsync($"dns:example.com?TYPE={recordType}",
            BuildDnsResponse("example.com", (ushort)recordType, 90, [.. expanded]));
        Assert.AreEqual(OracleResponseCode.Success, code);
        Assert.AreEqual(OracleResponseCode.Success, secondCode);
        CollectionAssert.AreEqual(secondPayload, payload);
        var (name, _, answers) = ParseEnvelope(payload);
        Assert.AreEqual("example.com", name);
        var answer = ParseAnswer(answers[0]);
        Assert.AreEqual("example.com", answer[0].GetString());
        Assert.AreEqual(Convert.ToBase64String(expanded.ToArray()), answer[3].GetString());
    }

    [TestMethod]
    public async Task TestPtrType()
    {
        List<byte> rdata = [];
        EncodeDnsName(rdata, "host.example.com");
        var (code, payload) = await QueryAsync("dns:1.0.0.127.in-addr.arpa?TYPE=PTR",
            BuildDnsResponse("1.0.0.127.in-addr.arpa", 12, 60, [.. rdata]));
        Assert.AreEqual(OracleResponseCode.Success, code);
        var (name, type, answers) = ParseEnvelope(payload);
        Assert.AreEqual("1.0.0.127.in-addr.arpa", name);
        Assert.AreEqual("PTR", type);
        var answer = ParseAnswer(answers[0]);
        Assert.AreEqual("PTR", answer[1].GetString());
        Assert.AreEqual(Convert.ToBase64String(rdata.ToArray()), answer[3].GetString());
    }

    [TestMethod]
    [DataRow("03616263")] // Missing root label
    [DataRow("C00C00")]   // Extra data after the name
    [DataRow("C0")]       // Incomplete pointer
    public async Task ProcessAsync_RejectsMalformedCname(string hex)
    {
        var (code, _) = await QueryAsync("dns:example.com?TYPE=CNAME",
            BuildDnsResponse("example.com", 5, 30, Convert.FromHexString(hex)));
        Assert.AreEqual(OracleResponseCode.Error, code);
    }

    [TestMethod]
    public async Task ProcessAsync_HandlesNameCompression()
    {
        // Build response with compression pointer in answer section
        List<byte> response = new();

        // Header
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.AddRange(new byte[] { 0x81, 0x80 }); // Flags
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT: 1
        response.AddRange(new byte[] { 0x00, 0x01 }); // ANCOUNT: 1
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT: 0

        // Question section - name starts at offset 12
        EncodeDnsName(response, "example.com");
        response.AddRange(new byte[] { 0x00, 0x01 }); // TYPE A
        response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN

        // Answer section with compression pointer to offset 12
        response.AddRange(new byte[] { 0xC0, 0x0C }); // Compression pointer to offset 12
        response.AddRange(new byte[] { 0x00, 0x01 }); // TYPE A
        response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN
        response.AddRange(new byte[] { 0x00, 0x00, 0x01, 0x2C }); // TTL: 300
        response.AddRange(new byte[] { 0x00, 0x04 }); // RDLENGTH: 4
        response.AddRange(new byte[] { 0x08, 0x08, 0x08, 0x08 }); // 8.8.8.8

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([.. response])
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual("example.com", answer0[0].GetString());
        Assert.AreEqual("8.8.8.8", answer0[3].GetString());
    }

    #endregion

    #region DNS Response Validation Tests

    [TestMethod]
    public async Task ProcessAsync_RejectsWrongContentType()
    {
        using var protocol = new OracleDnsProtocol(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not a DNS message")
        }));
        var (code, _) = await protocol.ProcessAsync(new Uri("dns:example.com"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.ContentTypeNotSupported, code);
    }

    [TestMethod]
    [DataRow(0x01)] // Query
    [DataRow(0x83)] // Truncated response
    [DataRow(0x89)] // Non-standard opcode
    public async Task ProcessAsync_RejectsInvalidFlags(int flags)
    {
        byte[] response = BuildDnsResponse("example.com", 1, 30, [1, 2, 3, 4]);
        response[2] = (byte)flags;
        var (code, _) = await QueryAsync("dns:example.com", response);
        Assert.AreEqual(OracleResponseCode.Error, code);
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsMismatchedResponseId()
    {
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 300, [1, 2, 3, 4]);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        }, echoDnsQueryId: false);
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "ID");
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsMismatchedQuestion()
    {
        byte[] dnsResponse = BuildDnsResponse("other.example.com", 1, 300, [1, 2, 3, 4]);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "question");
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsForwardCompressionPointer()
    {
        List<byte> response = new();
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.AddRange(new byte[] { 0x81, 0x80 }); // Flags
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT
        response.AddRange(new byte[] { 0x00, 0x01 }); // ANCOUNT
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT
        EncodeDnsName(response, "example.com");
        response.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x01 });
        response.AddRange(new byte[] { 0xC0, 0x20 }); // Forward pointer.
        response.AddRange(new byte[] { 0x00, 0x01, 0x00, 0x01 });
        response.AddRange(new byte[] { 0x00, 0x00, 0x01, 0x2C });
        response.AddRange(new byte[] { 0x00, 0x04, 0x08, 0x08, 0x08, 0x08 });

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([.. response])
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "backwards");
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsTruncatedTxtRecord()
    {
        byte[] dnsResponse = BuildDnsResponse("example.com", 16, 300, [0x05, (byte)'h', (byte)'i']);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com?TYPE=TXT"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "truncated");
    }

    #endregion

    #region Error Handling Tests

    [TestMethod]
    public async Task ProcessAsync_ReturnsErrorForHttpFailure()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "500");
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsTimeoutOnCancellation()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException());
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Timeout, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsTimeoutWhenBodyStallsPastTimeout()
    {
        LoadSettingsWithEndpoint("https://1.1.1.1/dns-query", timeoutMs: 200);
        using var bodyStream = new StallingAfterPartialBodyStream(new byte[] { 0x00, 0x01, 0x81, 0x80, 0x00 });
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(bodyStream)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        }, echoDnsQueryId: false);

        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com"), CancellationToken.None);

        Assert.IsTrue(bodyStream.FirstChunkRead);
        Assert.IsGreaterThanOrEqualTo(2, bodyStream.ReadCalls);
        Assert.AreEqual(OracleResponseCode.Timeout, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_PropagatesExternalCancellation()
    {
        LoadSettingsWithEndpoint("https://1.1.1.1/dns-query", timeoutMs: 5000);
        using var bodyStream = new StallingAfterPartialBodyStream(new byte[] { 0x00, 0x01, 0x81, 0x80, 0x00 });
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(bodyStream)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        }, echoDnsQueryId: false);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        using var protocol = new OracleDnsProtocol(handler);

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => protocol.ProcessAsync(new Uri("dns:example.com"), cts.Token));
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsErrorForServFail()
    {
        // SERVFAIL = RCODE 2
        byte[] dnsResponse = BuildDnsResponseWithRcode("example.com", 1, 2);
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "RCODE 2");
    }

    [TestMethod]
    public async Task ProcessAsync_ReturnsNotFoundForEmptyAnswer()
    {
        // NOERROR but no answers
        byte[] dnsResponse = BuildDnsResponseWithRcode("example.com", 1, 0);
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.NotFound, code);
        Assert.IsNull(payload);
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsPrivateResolverHost()
    {
        // Should reject before sending any request
        var handler = new StubHandler(_ => throw new InvalidOperationException("Should not send"));
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns://127.0.0.1/example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "Private resolver");
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsLocalhostResolverSuffix()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("Should not send"));
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns://sub.localhost/example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "Private resolver");
    }

    [TestMethod]
    public void ValidateEndpointAddresses_RejectsAnyResolvedPrivateAddress()
    {
        IPAddress[] addresses =
        [
            IPAddress.Parse("1.1.1.1"),
            IPAddress.Parse("10.0.0.10")
        ];

        Assert.ThrowsExactly<InvalidOperationException>(() => OracleDnsProtocol.ValidateEndpointAddresses(addresses));
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsUnsupportedRecordType()
    {
        using var protocol = new OracleDnsProtocol(new StubHandler(_ => throw new InvalidOperationException("Should not send")));
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com?TYPE=INVALID"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "INVALID");
    }

    #endregion

    #region Record Type Parsing Tests

    [TestMethod]
    public async Task ProcessAsync_AcceptsNumericRecordType()
    {
        byte[] rdata = [127, 0, 0, 1];
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 300, rdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        // Use numeric type 1 instead of "A"
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=1"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, type, _) = ParseEnvelope(payload);
        Assert.AreEqual("A", type);
    }

    [TestMethod]
    public async Task ProcessAsync_AcceptsCaseInsensitiveRecordType()
    {
        byte[] txtRdata = BuildTxtRdata("test");
        byte[] dnsResponse = BuildDnsResponse("example.com", 16, 300, txtRdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=txt"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
    }

    [TestMethod]
    public async Task ProcessAsync_RejectsOutOfRangeNumericRecordType()
    {
        using var protocol = new OracleDnsProtocol(new StubHandler(_ => throw new InvalidOperationException("Should not send")));
        (OracleResponseCode code, _, string? message) = await protocol.ProcessDetailedAsync(new Uri("dns:example.com?TYPE=70000"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Error, code);
        StringAssert.Contains(message, "70000");
    }

    #endregion

    #region Query Parameter Tests

    [TestMethod]
    public async Task ProcessAsync_AcceptsClass1AsIN()
    {
        byte[] rdata = [1, 2, 3, 4];
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 300, rdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _) = await protocol.ProcessAsync(new Uri("dns:example.com?CLASS=1"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
    }

    [TestMethod]
    public async Task ProcessAsync_AcceptsSemicolonSeparator()
    {
        byte[] txtRdata = BuildTxtRdata("test");
        byte[] dnsResponse = BuildDnsResponse("example.com", 16, 300, txtRdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        // RFC 4501 uses semicolon as separator
        (OracleResponseCode code, _) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=TXT;CLASS=IN"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
    }

    [TestMethod]
    public async Task ProcessAsync_AcceptsAmpersandSeparator()
    {
        byte[] txtRdata = BuildTxtRdata("test");
        byte[] dnsResponse = BuildDnsResponse("example.com", 16, 300, txtRdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, _) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=TXT&CLASS=IN"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
    }

    #endregion

    #region Multiple Answers Tests

    [TestMethod]
    public async Task ProcessAsync_HandlesMultipleAnswers()
    {
        // Build response with multiple A records
        List<byte> response = new();

        // Header
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.AddRange(new byte[] { 0x81, 0x80 }); // Flags
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT: 1
        response.AddRange(new byte[] { 0x00, 0x03 }); // ANCOUNT: 3
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT: 0

        // Question section
        EncodeDnsName(response, "example.com");
        response.AddRange(new byte[] { 0x00, 0x01 }); // TYPE A
        response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN

        // Three answer records
        byte[][] ips = [[1, 1, 1, 1], [8, 8, 8, 8], [9, 9, 9, 9]];
        foreach (byte[] ip in ips)
        {
            EncodeDnsName(response, "example.com");
            response.AddRange(new byte[] { 0x00, 0x01 }); // TYPE A
            response.AddRange(new byte[] { 0x00, 0x01 }); // CLASS IN
            response.AddRange(new byte[] { 0x00, 0x00, 0x01, 0x2C }); // TTL: 300
            response.AddRange(new byte[] { 0x00, 0x04 }); // RDLENGTH: 4
            response.AddRange(ip);
        }

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([.. response])
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        Assert.AreEqual(3, answers.Count);
        Assert.AreEqual("1.1.1.1", ParseAnswer(answers[0])[3].GetString());
        Assert.AreEqual("8.8.8.8", ParseAnswer(answers[1])[3].GetString());
        Assert.AreEqual("9.9.9.9", ParseAnswer(answers[2])[3].GetString());
    }

    #endregion

    #region TTL Tests

    [TestMethod]
    public async Task ProcessAsync_NormalizesTtlValue()
    {
        byte[] rdata = [1, 2, 3, 4];
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 86400, rdata);

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        });
        using var protocol = new OracleDnsProtocol(handler);
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(new Uri("dns:example.com?TYPE=A"), CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        var (_, _, answers) = ParseEnvelope(payload);
        VmStruct answer0 = ParseAnswer(answers[0]);
        Assert.AreEqual(0u, (uint)answer0[2].GetInteger());
    }

    #endregion

    #region URI Parsing Edge Cases

    [TestMethod]
    public void BuildQueryName_UnescapesOnce()
    {
        Assert.AreEqual("example%2ecom", OracleDnsProtocol.BuildQueryName(new Uri("dns:example%252ecom")));
    }

    [TestMethod]
    public void BuildDnsQuery_PreservesEscapedDots()
    {
        string name = OracleDnsProtocol.BuildQueryName(new Uri("dns:foo%5C.bar.example"));
        byte[] query = OracleDnsProtocol.BuildDnsQuery(name, 1);
        CollectionAssert.AreEqual("\u0007foo.bar\u0007example\0"u8.ToArray(), query[12..^4]);
    }

    [TestMethod]
    [DataRow("dns:foo%5C.", @"foo\.")]
    [DataRow("dns:foo%5C..", @"foo\.")]
    [DataRow("dns:foo%5C%5C.", @"foo\\")]
    public void BuildQueryName_OnlyStripsUnescapedRootDot(string url, string expected)
    {
        Assert.AreEqual(expected, OracleDnsProtocol.BuildQueryName(new Uri(url)));
    }

    [TestMethod]
    public void BuildQueryName_RejectsRepeatedRootDot()
    {
        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildQueryName(new Uri("dns:example.com..")));
    }

    [TestMethod]
    public void BuildDnsQuery_RejectsNonAsciiLabels()
    {
        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildQueryName(new Uri("dns:m%C3%BCnchen.example")));
        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildDnsQuery("mÃ¼nchen.example", 1));
    }

    [TestMethod]
    public void BuildDnsQuery_LimitsDecodedLabelLength()
    {
        string label = new string('a', 62) + @"\.";
        byte[] query = OracleDnsProtocol.BuildDnsQuery(label, 1);
        Assert.AreEqual(63, (int)query[12]);
        Assert.AreEqual((byte)'.', query[75]);
        Assert.ThrowsExactly<FormatException>(() => OracleDnsProtocol.BuildDnsQuery(label + "a", 1));
    }

    [TestMethod]
    public void BuildQueryName_HandlesPercentEncoding()
    {
        // %2e is encoded dot
        var uri = new Uri("dns:example%2ecom");
        string name = OracleDnsProtocol.BuildQueryName(uri);
        Assert.AreEqual("example.com", name);
    }

    [TestMethod]
    public void BuildQueryName_TrimsTrailingDots()
    {
        var uri = new Uri("dns:example.com.");
        string name = OracleDnsProtocol.BuildQueryName(uri);
        Assert.AreEqual("example.com", name);
    }

    #endregion

    #region User-Specified Authority Tests

    [TestMethod]
    public async Task ProcessAsync_UsesAuthorityFromUri()
    {
        byte[] rdata = [1, 2, 3, 4];
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 300, rdata);

        Uri? capturedUri = null;
        var handler = new StubHandler(request =>
        {
            capturedUri = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(dnsResponse)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
                }
            };
        });
        using var protocol = new OracleDnsProtocol(handler);

        (OracleResponseCode code, _) = await protocol.ProcessAsync(
            new Uri("dns://8.8.8.8/example.com?TYPE=A"),
            CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        Assert.IsNotNull(capturedUri);
        Assert.AreEqual("8.8.8.8", capturedUri!.Host);
        Assert.AreEqual("/dns-query", capturedUri.AbsolutePath);
        Assert.AreEqual("https", capturedUri.Scheme);
    }

    [TestMethod]
    public async Task ProcessAsync_FallsBackToConfiguredEndpoint()
    {
        byte[] rdata = [1, 2, 3, 4];
        byte[] dnsResponse = BuildDnsResponse("example.com", 1, 300, rdata);

        Uri? capturedUri = null;
        var handler = new StubHandler(request =>
        {
            capturedUri = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(dnsResponse)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
                }
            };
        });
        using var protocol = new OracleDnsProtocol(handler);

        // No authority - should use configured endpoint
        (OracleResponseCode code, _) = await protocol.ProcessAsync(
            new Uri("dns:example.com?TYPE=A"),
            CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        Assert.IsNotNull(capturedUri);
        // Should use the configured endpoint from LoadSettings()
        Assert.AreEqual("1.1.1.1", capturedUri!.Host);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_UserSpecifiedAuthority_GoogleDoH()
    {
        if (!ShouldRunLiveDoHTests()) return;
        LoadSettingsWithEndpoint("https://cloudflare-dns.com/dns-query"); // Configure Cloudflare as default
        using var protocol = new OracleDnsProtocol();

        // But use Google via authority
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(
            new Uri("dns://dns.google/google.com?TYPE=A"),
            CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        Assert.IsNotNull(payload);
        var (name, _, _) = ParseEnvelope(payload);
        Assert.AreEqual("google.com", name);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_UserSpecifiedAuthority_CloudflareDoH()
    {
        if (!ShouldRunLiveDoHTests()) return;
        LoadSettingsWithEndpoint("https://dns.google/dns-query"); // Configure Google as default
        using var protocol = new OracleDnsProtocol();

        // But use Cloudflare via authority
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(
            new Uri("dns://cloudflare-dns.com/cloudflare.com?TYPE=A"),
            CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code);
        Assert.IsNotNull(payload);
        var (name, _, _) = ParseEnvelope(payload);
        Assert.AreEqual("cloudflare.com", name);
    }

    #endregion

    #region Real DoH Integration Tests (RFC 8484)

    /// <summary>
    /// Integration test against Cloudflare DoH (https://cloudflare-dns.com/dns-query).
    /// Verifies RFC 8484 application/dns-message format works with real service.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_CloudflareDoH_ResolvesARecord()
    {
        await TestRealDoHEndpoint("https://cloudflare-dns.com/dns-query", "cloudflare.com", "A");
    }

    /// <summary>
    /// Integration test against Google DoH (https://dns.google/dns-query).
    /// Verifies RFC 8484 application/dns-message format works with real service.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_GoogleDoH_ResolvesARecord()
    {
        await TestRealDoHEndpoint("https://dns.google/dns-query", "google.com", "A");
    }

    /// <summary>
    /// Integration test against Quad9 DoH (https://dns.quad9.net/dns-query).
    /// Verifies RFC 8484 application/dns-message format works with real service.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_Quad9DoH_ResolvesARecord()
    {
        await TestRealDoHEndpoint("https://dns.quad9.net/dns-query", "quad9.net", "A");
    }

    /// <summary>
    /// Integration test for TXT record resolution.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_CloudflareDoH_ResolvesTxtRecord()
    {
        await TestRealDoHEndpoint("https://cloudflare-dns.com/dns-query", "cloudflare.com", "TXT");
    }

    /// <summary>
    /// Integration test for AAAA (IPv6) record resolution.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_GoogleDoH_ResolvesAAAARecord()
    {
        await TestRealDoHEndpoint("https://dns.google/dns-query", "google.com", "AAAA");
    }

    /// <summary>
    /// Integration test for NXDOMAIN response.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    public async Task Integration_CloudflareDoH_ReturnsNotFoundForNxDomain()
    {
        if (!ShouldRunLiveDoHTests()) return;
        LoadSettingsWithEndpoint("https://cloudflare-dns.com/dns-query");
        using var protocol = new OracleDnsProtocol();
        (OracleResponseCode code, _) = await protocol.ProcessAsync(
            new Uri("dns:this-domain-does-not-exist-12345.invalid"),
            CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.NotFound, code);
    }

    private static async Task TestRealDoHEndpoint(string endpoint, string domain, string recordType)
    {
        if (!ShouldRunLiveDoHTests()) return;
        LoadSettingsWithEndpoint(endpoint);
        using var protocol = new OracleDnsProtocol();
        (OracleResponseCode code, byte[]? payload) = await protocol.ProcessAsync(
            new Uri($"dns:{domain}?TYPE={recordType}"),
            CancellationToken.None);

        Assert.AreEqual(OracleResponseCode.Success, code, $"Failed to resolve {domain} via {endpoint}");
        Assert.IsNotNull(payload);

        var (name, type, answers) = ParseEnvelope(payload);
        Assert.AreEqual(domain, name);
        Assert.AreEqual(recordType, type);
        Assert.IsGreaterThan(0, answers.Count, $"Expected at least one answer for {domain}");
    }

    private static bool ShouldRunLiveDoHTests()
    {
        return string.Equals(Environment.GetEnvironmentVariable("NEO_RUN_LIVE_DOH_TESTS"), "1", StringComparison.Ordinal);
    }

    private static void LoadSettingsWithEndpoint(string dnsEndpoint, int timeoutMs = 10000)
    {
        var values = new Dictionary<string, string?>
        {
            ["PluginConfiguration:Network"] = "5195086",
            ["PluginConfiguration:Nodes:0"] = "http://127.0.0.1:20332",
            ["PluginConfiguration:AllowedContentTypes:0"] = "application/json",
            ["PluginConfiguration:Https:Timeout"] = "5000",
            ["PluginConfiguration:NeoFS:EndPoint"] = "http://127.0.0.1:8080",
            ["PluginConfiguration:NeoFS:Timeout"] = "15000",
            ["PluginConfiguration:Dns:EndPoint"] = dnsEndpoint,
            ["PluginConfiguration:Dns:Timeout"] = timeoutMs.ToString(CultureInfo.InvariantCulture)
        };
        IConfigurationSection section = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build()
            .GetSection("PluginConfiguration");
        OracleSettings.Load(section);
    }

    #endregion

    private static void LoadSettings()
    {
        var values = new Dictionary<string, string?>
        {
            ["PluginConfiguration:Network"] = "5195086",
            ["PluginConfiguration:Nodes:0"] = "http://127.0.0.1:20332",
            ["PluginConfiguration:AllowedContentTypes:0"] = "application/json",
            ["PluginConfiguration:Https:Timeout"] = "5000",
            ["PluginConfiguration:NeoFS:EndPoint"] = "http://127.0.0.1:8080",
            ["PluginConfiguration:NeoFS:Timeout"] = "15000",
            ["PluginConfiguration:Dns:EndPoint"] = "https://1.1.1.1/dns-query",
            ["PluginConfiguration:Dns:Timeout"] = "3000"
        };
        IConfigurationSection section = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build()
            .GetSection("PluginConfiguration");
        OracleSettings.Load(section);
    }

    /// <summary>
    /// Builds a DNS response message in wire format (RFC 1035).
    /// </summary>
    private static byte[] BuildDnsResponse(string name, ushort type, uint ttl, byte[] rdata, ushort answerClass = 1)
    {
        List<byte> response = new();

        // Header (12 bytes)
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.AddRange(new byte[] { 0x81, 0x80 }); // Flags: response, recursion desired, recursion available
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT: 1
        response.AddRange(new byte[] { 0x00, 0x01 }); // ANCOUNT: 1
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT: 0

        // Question section
        EncodeDnsName(response, name);
        response.Add((byte)(type >> 8));
        response.Add((byte)(type & 0xFF));
        response.Add(0x00);
        response.Add(0x01); // CLASS IN

        // Answer section
        EncodeDnsName(response, name);
        response.Add((byte)(type >> 8));
        response.Add((byte)(type & 0xFF));
        response.Add((byte)(answerClass >> 8));
        response.Add((byte)(answerClass & 0xFF));

        // TTL (4 bytes)
        response.Add((byte)(ttl >> 24));
        response.Add((byte)(ttl >> 16));
        response.Add((byte)(ttl >> 8));
        response.Add((byte)(ttl & 0xFF));

        // RDLENGTH and RDATA
        response.Add((byte)(rdata.Length >> 8));
        response.Add((byte)(rdata.Length & 0xFF));
        response.AddRange(rdata);

        return [.. response];
    }

    /// <summary>
    /// Builds a DNS response with a specific RCODE (no answers).
    /// </summary>
    private static byte[] BuildDnsResponseWithRcode(string name, ushort type, int rcode)
    {
        List<byte> response = new();

        // Header (12 bytes)
        response.AddRange(new byte[] { 0x00, 0x01 }); // ID
        response.Add(0x81); // QR=1, Opcode=0, AA=0, TC=0, RD=1
        response.Add((byte)(0x80 | (rcode & 0x0F))); // RA=1, Z=0, RCODE
        response.AddRange(new byte[] { 0x00, 0x01 }); // QDCOUNT: 1
        response.AddRange(new byte[] { 0x00, 0x00 }); // ANCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // NSCOUNT: 0
        response.AddRange(new byte[] { 0x00, 0x00 }); // ARCOUNT: 0

        // Question section
        EncodeDnsName(response, name);
        response.Add((byte)(type >> 8));
        response.Add((byte)(type & 0xFF));
        response.Add(0x00);
        response.Add(0x01); // CLASS IN

        return [.. response];
    }

    /// <summary>
    /// Encodes a domain name in DNS wire format.
    /// </summary>
    private static void EncodeDnsName(List<byte> buffer, string name)
    {
        string[] labels = name.TrimEnd('.').Split('.');
        foreach (string label in labels)
        {
            byte[] labelBytes = Encoding.ASCII.GetBytes(label);
            buffer.Add((byte)labelBytes.Length);
            buffer.AddRange(labelBytes);
        }
        buffer.Add(0x00); // Root label
    }

    /// <summary>
    /// Builds TXT record RDATA (length-prefixed strings).
    /// </summary>
    private static byte[] BuildTxtRdata(string text)
    {
        List<byte> rdata = new();
        byte[] textBytes = Encoding.UTF8.GetBytes(text);

        // TXT records are split into 255-byte chunks
        int offset = 0;
        while (offset < textBytes.Length)
        {
            int chunkLength = Math.Min(255, textBytes.Length - offset);
            rdata.Add((byte)chunkLength);
            rdata.AddRange(textBytes.Skip(offset).Take(chunkLength));
            offset += chunkLength;
        }

        return [.. rdata];
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> responder;
        private readonly bool echoDnsQueryId;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder, bool echoDnsQueryId = true)
        {
            this.responder = responder;
            this.echoDnsQueryId = echoDnsQueryId;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = responder(request);
            if (!echoDnsQueryId || request.Content is null || response.Content is null)
                return response;

            if (request.Content.Headers.ContentType?.MediaType != "application/dns-message"
                || response.Content.Headers.ContentType?.MediaType != "application/dns-message")
                return response;

            byte[] query = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            byte[] responseBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (query.Length < 2 || responseBytes.Length < 2)
                return response;

            responseBytes[0] = query[0];
            responseBytes[1] = query[1];

            ByteArrayContent content = new(responseBytes);
            foreach (var header in response.Content.Headers)
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = content;
            return response;
        }
    }

    private sealed class StallingAfterPartialBodyStream : Stream
    {
        private readonly byte[] initialChunk;
        private int readCalls;

        public StallingAfterPartialBodyStream(byte[] initialChunk)
        {
            this.initialChunk = initialChunk;
        }

        public bool FirstChunkRead => readCalls > 0;
        public int ReadCalls => readCalls;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int call = Interlocked.Increment(ref readCalls);
            if (call == 1)
            {
                initialChunk.AsMemory().CopyTo(buffer);
                return initialChunk.Length;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [TestMethod]
    public async Task ProcessBytesAsync_RedactsPayloadInLogAndFilterRejectsNonEmptyFilter()
    {
        byte[] txtRdata = BuildTxtRdata("hello");
        byte[] dnsResponse = BuildDnsResponse("example.com", 16, 300, txtRdata);
        using var protocol = new OracleDnsProtocol(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(dnsResponse)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message") }
            }
        }));
        IOracleProtocol oracleProtocol = protocol;
        var (code, data, logData) = await oracleProtocol.ProcessBytesAsync(new Uri("dns:example.com?TYPE=TXT"), CancellationToken.None);
        Assert.AreEqual(OracleResponseCode.Success, code);
        Assert.IsNotNull(data);
        Assert.AreEqual($"<stackitem:{data.Length} bytes>", logData);
        Assert.AreSame(data, oracleProtocol.Filter(data, string.Empty));
        Assert.ThrowsExactly<InvalidOperationException>(() => oracleProtocol.Filter(data, "$"));
    }

    [TestMethod]
    public async Task InterfaceProcessAsync_ThrowsNotSupportedException()
    {
        using var protocol = new OracleDnsProtocol(new StubHandler(_ => throw new InvalidOperationException("Should not send")));
        IOracleProtocol oracleProtocol = protocol;
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => oracleProtocol.ProcessAsync(new Uri("dns:example.com"), CancellationToken.None));
    }
}
