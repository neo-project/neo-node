// Copyright (C) 2015-2027 The Neo Project.
//
// OracleDnsProtocol.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable
using Neo.Network.P2P.Payloads;
using Neo.VM;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using VmArray = Neo.VM.Types.Array;
using VmByteString = Neo.VM.Types.ByteString;
using VmInteger = Neo.VM.Types.Integer;
using VmStruct = Neo.VM.Types.Struct;

namespace Neo.Plugins.OracleService.Protocols;

/// <summary>
/// DNS oracle protocol implementing RFC 8484 (DNS over HTTPS) with application/dns-message format.
/// </summary>
class OracleDnsProtocol : IOracleProtocol
{
    private const int DnsHeaderSize = 12;
    private static readonly MediaTypeHeaderValue DnsMessageMediaType = new("application/dns-message");
    private sealed class ResponseTooLargeException : Exception { }
    private sealed class UnsupportedContentTypeException : Exception { }

    /// <summary>
    /// Represents a parsed DNS resource record from wire format (RFC 1035).
    /// </summary>
    private sealed class DnsResourceRecord
    {
        public required string Name { get; set; }
        public ushort Type { get; set; }
        public ushort Class { get; set; }
        public uint Ttl { get; set; }
        public required byte[] RData { get; set; }
    }

    /// <summary>
    /// Represents a parsed DNS response message (RFC 1035).
    /// </summary>
    private sealed class DnsMessage
    {
        public ushort Id { get; set; }
        public ushort Flags { get; set; }
        public int ResponseCode => Flags & 0x0F;
        public List<DnsResourceRecord> Answers { get; } = [];
    }

    private sealed class ResultAnswer
    {
        public required string Name { get; set; }
        public required string Type { get; set; }
        public uint Ttl { get; set; }
        public required string Data { get; set; }
    }

    private static readonly IReadOnlyDictionary<string, int> RecordTypeLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = 1,
        ["NS"] = 2,
        ["CNAME"] = 5,
        ["SOA"] = 6,
        ["PTR"] = 12,
        ["MX"] = 15,
        ["TXT"] = 16,
        ["AAAA"] = 28,
        ["SRV"] = 33,
        ["CERT"] = 37,
        ["DNSKEY"] = 48,
        ["TLSA"] = 52,
    };

    private static readonly IReadOnlyDictionary<int, string> ReverseRecordTypeLookup =
        RecordTypeLookup.ToDictionary(p => p.Value, p => p.Key);

    private readonly HttpClient client;
    private readonly object syncRoot = new();
    private bool configured;
    private Uri? endpoint;
    private TimeSpan timeout;

    public OracleDnsProtocol(HttpMessageHandler? handler = null)
    {
        // Do not allow automatic redirects; resolver endpoints must be explicitly allowed.
        client = handler is null ? new HttpClient(CreateDefaultHandler()) : new HttpClient(handler);
        CustomAttributeData attribute = Assembly.GetExecutingAssembly().CustomAttributes.First(p => p.AttributeType == typeof(AssemblyInformationalVersionAttribute));
        string version = attribute.ConstructorArguments[0].Value as string ?? "unknown";
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NeoOracleService", version));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
    }

    public void Configure()
    {
        EnsureConfigured(force: true);
    }

    public void Dispose()
    {
        client.Dispose();
    }

    public async Task<(OracleResponseCode, byte[]?)> ProcessAsync(Uri uri, CancellationToken cancellation)
    {
        (OracleResponseCode code, byte[]? data, _) = await ProcessDetailedAsync(uri, cancellation);
        return (code, data);
    }

    Task<(OracleResponseCode, string)> IOracleProtocol.ProcessAsync(Uri uri, CancellationToken cancellation)
        => throw new NotSupportedException("Use ProcessBytesAsync for dns: requests.");

    async Task<(OracleResponseCode Code, byte[] Data, string LogData)> IOracleProtocol.ProcessBytesAsync(Uri uri, CancellationToken cancellation)
    {
        (OracleResponseCode code, byte[]? data, string? logData) = await ProcessDetailedAsync(uri, cancellation);
        return (code, data!, logData!);
    }

    byte[] IOracleProtocol.Filter(byte[] data, string filterArgs)
    {
        if (!string.IsNullOrEmpty(filterArgs))
            throw new InvalidOperationException("Filter is not supported for dns: requests.");
        if (data is null)
            throw new InvalidOperationException("Missing DNS stack item payload.");
        return data;
    }

    internal async Task<(OracleResponseCode Code, byte[]? Data, string? LogData)> ProcessDetailedAsync(Uri uri, CancellationToken cancellation)
    {
        EnsureConfigured();

        string queryName;
        NameValueCollection query;
        Uri resolverEndpoint;
        try
        {
            query = ParseQueryString(uri.Query);
            queryName = BuildQueryName(uri);
            ValidateClass(query);
            resolverEndpoint = GetResolverEndpoint(uri);
        }
        catch (Exception ex)
        {
            return (OracleResponseCode.Error, null, ex.Message);
        }

        int recordType;
        string recordTypeLabel;
        try
        {
            recordType = ParseRecordType(query);
            recordTypeLabel = GetRecordTypeLabel(recordType);
        }
        catch (Exception ex)
        {
            return (OracleResponseCode.Error, null, ex.Message);
        }

        OracleService.PluginLogger?.Debug("Request: {QueryName} ({RecordType}) via {Host}", queryName, recordTypeLabel, resolverEndpoint.Host);

        DnsMessage dnsResponse;
        try
        {
            dnsResponse = await ResolveAsync(queryName, (ushort)recordType, resolverEndpoint, cancellation);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (OracleResponseCode.Timeout, null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ResponseTooLargeException)
        {
            return (OracleResponseCode.ResponseTooLarge, null, null);
        }
        catch (UnsupportedContentTypeException)
        {
            return (OracleResponseCode.ContentTypeNotSupported, null, null);
        }
        catch (Exception ex)
        {
            return (OracleResponseCode.Error, null, ex.Message);
        }

        // RCODE 3 = NXDOMAIN
        if (dnsResponse.ResponseCode == 3)
            return (OracleResponseCode.NotFound, null, null);

        if (dnsResponse.ResponseCode != 0)
            return (OracleResponseCode.Error, null, $"DNS error (RCODE {dnsResponse.ResponseCode})");

        if (dnsResponse.Answers.Count == 0)
            return (OracleResponseCode.NotFound, null, null);

        ResultAnswer[] answers;
        try
        {
            answers = dnsResponse.Answers
                .Select(a => new ResultAnswer
                {
                    Name = a.Name,
                    Type = GetRecordTypeLabel(a.Type),
                    Ttl = 0,
                    Data = FormatRData(a.Type, a.RData)
                })
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.Type, StringComparer.Ordinal)
                .ThenBy(a => a.Data, StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex)
        {
            return (OracleResponseCode.Error, null, ex.Message);
        }

        byte[] stackBytes;
        try
        {
            stackBytes = SerializeStackItemEnvelope(queryName, recordTypeLabel, answers);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return (OracleResponseCode.ResponseTooLarge, null, null);
        }

        string logSummary = stackBytes.Length == 0 ? "<stackitem:empty>" : $"<stackitem:{stackBytes.Length} bytes>";
        return (OracleResponseCode.Success, stackBytes, logSummary);
    }

    private static byte[] SerializeStackItemEnvelope(string name, string recordType, IEnumerable<ResultAnswer> answers)
    {
        var envelope = new VmStruct
        {
            new VmByteString(Encoding.UTF8.GetBytes(name ?? string.Empty)),
            new VmByteString(Encoding.UTF8.GetBytes(recordType ?? string.Empty))
        };

        var answerArray = new VmArray();
        foreach (var answer in answers ?? Enumerable.Empty<ResultAnswer>())
        {
            var item = new VmStruct
            {
                new VmByteString(Encoding.UTF8.GetBytes(answer?.Name ?? string.Empty)),
                new VmByteString(Encoding.UTF8.GetBytes(answer?.Type ?? string.Empty)),
                new VmInteger((long)(answer?.Ttl ?? 0)),
                new VmByteString(Encoding.UTF8.GetBytes(answer?.Data ?? string.Empty))
            };
            answerArray.Add(item);
        }

        envelope.Add(answerArray);

        return Neo.SmartContract.BinarySerializer.Serialize(envelope, ExecutionEngineLimits.Default with
        {
            MaxItemSize = (uint)OracleResponse.MaxResultSize
        });
    }

    /// <summary>
    /// Sends a DNS query using RFC 8484 POST method with application/dns-message format.
    /// </summary>
    private async Task<DnsMessage> ResolveAsync(string name, ushort type, Uri resolverEndpoint, CancellationToken cancellation)
    {
        byte[] queryMessage = BuildDnsQuery(name, type);
        ushort queryId = BinaryPrimitives.ReadUInt16BigEndian(queryMessage.AsSpan(0, 2));

        using ByteArrayContent content = new(queryMessage);
        content.Headers.ContentType = DnsMessageMediaType;

        using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeoutSource.CancelAfter(timeout);
        CancellationToken requestCancellation = timeoutSource.Token;

        await EnsureEndpointAllowed(resolverEndpoint, requestCancellation);

        using HttpRequestMessage request = new(HttpMethod.Post, resolverEndpoint)
        {
            Content = content,
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher
        };

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCancellation);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"DoH endpoint returned {(int)response.StatusCode} ({response.StatusCode})");
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, DnsMessageMediaType.MediaType, StringComparison.OrdinalIgnoreCase))
            throw new UnsupportedContentTypeException();

        if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength > OracleResponse.MaxResultSize)
            throw new ResponseTooLargeException();

        using Stream stream = await response.Content.ReadAsStreamAsync(requestCancellation);
        byte[] responseData = await ReadResponseContentAsync(stream, requestCancellation);
        return ParseDnsResponse(responseData, queryId, name, type);
    }

    private static async Task<byte[]> ReadResponseContentAsync(Stream stream, CancellationToken cancellation)
    {
        PipeReader reader = PipeReader.Create(stream);
        try
        {
            using MemoryStream buffer = new();
            while (true)
            {
                ReadResult result = await reader.ReadAsync(cancellation);
                ReadOnlySequence<byte> sequence = result.Buffer;

                if (buffer.Length + sequence.Length > OracleResponse.MaxResultSize)
                    throw new ResponseTooLargeException();

                foreach (ReadOnlyMemory<byte> segment in sequence)
                    buffer.Write(segment.Span);

                reader.AdvanceTo(sequence.End);

                if (result.IsCompleted)
                    return buffer.ToArray();
            }
        }
        finally
        {
            await reader.CompleteAsync();
        }
    }

    private async Task EnsureEndpointAllowed(Uri resolverEndpoint, CancellationToken cancellation)
    {
        if (OracleSettings.Default.AllowPrivateHost)
            return;

        _ = await ResolveEndpointAddressesAsync(resolverEndpoint.Host, cancellation);
    }

    private static HttpMessageHandler CreateDefaultHandler()
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = ConnectToAllowedEndpointAsync
        };
    }

    private static async ValueTask<Stream> ConnectToAllowedEndpointAsync(SocketsHttpConnectionContext context, CancellationToken cancellation)
    {
        IPAddress[] addresses = await ResolveEndpointAddressesAsync(context.DnsEndPoint.Host, cancellation);
        SocketException? lastSocketException = null;

        foreach (IPAddress address in addresses)
        {
            Socket socket = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellation);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                lastSocketException = ex;
            }
        }

        throw lastSocketException ?? new SocketException((int)SocketError.HostUnreachable);
    }

    internal static async Task<IPAddress[]> ResolveEndpointAddressesAsync(string host, CancellationToken cancellation)
    {
        if (!OracleSettings.Default.AllowPrivateHost && IsPrivateEndpoint(host))
            throw new InvalidOperationException("Private resolver endpoints are not allowed.");

        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out IPAddress? address)
                ? [address]
                : await Dns.GetHostAddressesAsync(host, cancellation);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Failed to resolve resolver endpoint: {ex.Message}", ex);
        }

        if (addresses.Length == 0)
            throw new InvalidOperationException("Failed to resolve resolver endpoint.");

        return ValidateEndpointAddresses(addresses);
    }

    internal static IPAddress[] ValidateEndpointAddresses(IPAddress[] addresses)
    {
        if (!OracleSettings.Default.AllowPrivateHost && addresses.Any(p => p.IsInternal()))
            throw new InvalidOperationException("Private resolver endpoints are not allowed.");

        return addresses;
    }

    private static bool IsPrivateEndpoint(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;

        host = host.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (IPAddress.TryParse(host, out IPAddress? address))
            return address.IsInternal();

        return false;
    }

    /// <summary>
    /// Gets the DoH resolver endpoint from the URI authority or falls back to the configured default.
    /// Per RFC 4501, the authority component specifies the DNS server to query.
    /// </summary>
    private Uri GetResolverEndpoint(Uri uri)
    {
        // Check if URI has an authority (e.g., dns://resolver.example.com/domain)
        if (!string.IsNullOrEmpty(uri.Host))
        {
            // Build DoH endpoint from the authority
            // Default to HTTPS and /dns-query path per RFC 8484
            UriBuilder builder = new()
            {
                Scheme = "https",
                Host = uri.Host,
                Path = "/dns-query"
            };

            if (uri.Port > 0 && uri.Port != 443)
                builder.Port = uri.Port;

            return builder.Uri;
        }

        // Fall back to configured endpoint
        return endpoint ?? throw new InvalidOperationException("DNS settings are not loaded.");
    }

    /// <summary>
    /// Builds a DNS query message in wire format (RFC 1035).
    /// </summary>
    internal static byte[] BuildDnsQuery(string name, ushort type)
    {
        // Estimate size: header (12) + name (name.Length + 2 for length bytes + 1 for null) + type (2) + class (2)
        List<byte> message = new(DnsHeaderSize + name.Length + 5 + 4);

        // Header section (12 bytes)
        // ID: random identifier
        ushort id = (ushort)Random.Shared.Next(0, 65536);
        message.Add((byte)(id >> 8));
        message.Add((byte)(id & 0xFF));

        // Flags: standard query, recursion desired (0x0100)
        message.Add(0x01);
        message.Add(0x00);

        // QDCOUNT: 1 question
        message.Add(0x00);
        message.Add(0x01);

        // ANCOUNT, NSCOUNT, ARCOUNT: 0
        message.AddRange(new byte[6]);

        // Question section
        // QNAME: domain name in label format
        EncodeDnsName(message, name);

        // QTYPE
        message.Add((byte)(type >> 8));
        message.Add((byte)(type & 0xFF));

        // QCLASS: IN (1)
        message.Add(0x00);
        message.Add(0x01);

        return [.. message];
    }

    /// <summary>
    /// Encodes a domain name in DNS wire format (RFC 1035 section 4.1.2).
    /// </summary>
    private static void EncodeDnsName(List<byte> buffer, string name)
    {
        if (string.IsNullOrEmpty(name) || name == ".")
        {
            buffer.Add(0x00);
            return;
        }

        int start = buffer.Count;
        for (int i = 0; i < name.Length;)
        {
            int label = buffer.Count;
            buffer.Add(0);
            while (i < name.Length)
            {
                char c = name[i++];
                if (c == '.') break;
                if (c == '\\')
                {
                    if (i == name.Length || name[i] is not ('.' or '\\'))
                        throw new FormatException("Invalid DNS name escape.");
                    c = name[i++];
                }
                if (!char.IsAscii(c))
                    throw new FormatException("Use ASCII or Punycode DNS labels.");
                if (buffer.Count - label > 63)
                    throw new FormatException("DNS label exceeds 63 octets.");
                buffer.Add((byte)c);
            }
            int length = buffer.Count - label - 1;
            if (length == 0)
                throw new FormatException("DNS name contains an empty label.");
            buffer[label] = (byte)length;
            if (buffer.Count - start + 1 > 255)
                throw new FormatException("DNS name exceeds 255 octets.");
        }
        buffer.Add(0x00); // Root label
    }

    /// <summary>
    /// Parses a DNS response message from wire format (RFC 1035).
    /// </summary>
    private static DnsMessage ParseDnsResponse(byte[] data, ushort expectedId, string expectedName, ushort expectedType)
    {
        if (data is null || data.Length < DnsHeaderSize)
            throw new FormatException("DNS response too short.");

        DnsMessage message = new()
        {
            Id = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(0, 2)),
            Flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2, 2))
        };

        if (message.Id != expectedId)
            throw new FormatException("DNS response ID does not match the query.");

        // A complete standard response has QR=1, OPCODE=0 and TC=0.
        if ((message.Flags & 0xFA00) != 0x8000)
            throw new FormatException("Expected a complete standard DNS response.");

        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4, 2));
        ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6, 2));

        int offset = DnsHeaderSize;

        if (qdCount != 1)
            throw new FormatException("DNS response must contain exactly one question.");

        (string questionName, int questionOffset) = DecodeDnsName(data, offset);
        offset = questionOffset;
        if (offset + 4 > data.Length)
            throw new FormatException("DNS response truncated in question section.");

        ushort questionType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
        ushort questionClass = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 2, 2));
        offset += 4;

        if (!questionName.Equals(expectedName, StringComparison.OrdinalIgnoreCase)
            || questionType != expectedType
            || questionClass != 1)
            throw new FormatException("DNS response question does not match the query.");

        // Parse answer section
        for (int i = 0; i < anCount; i++)
        {
            (string name, int newOffset) = DecodeDnsName(data, offset);
            offset = newOffset;

            if (offset + 10 > data.Length)
                throw new FormatException("DNS response truncated in answer section.");

            ushort type = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
            ushort cls = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 2, 2));
            if (cls != 1)
                throw new FormatException("DNS answer class must be IN.");

            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset + 4, 4));
            ushort rdLength = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 8, 2));
            offset += 10;

            if (offset + rdLength > data.Length)
                throw new FormatException("DNS response truncated in RDATA.");

            byte[] rdata = ReadRData(data, offset, rdLength, type);
            offset += rdLength;

            message.Answers.Add(new DnsResourceRecord
            {
                Name = name,
                Type = type,
                Class = cls,
                Ttl = ttl,
                RData = rdata
            });
        }

        return message;
    }

    // Compression pointers refer to the full message. Expand name fields before
    // copying RDATA so equivalent answers serialize identically across resolvers.
    private static byte[] ReadRData(byte[] data, int offset, int length, ushort type)
    {
        if (type is not (2 or 5 or 6 or 12 or 15 or 33))
            return data.AsSpan(offset, length).ToArray();

        int end = offset + length;
        int prefix = type switch { 15 => 2, 33 => 6, _ => 0 }; // MX preference or SRV priority, weight, port
        int suffix = type == 6 ? 20 : 0; // SOA has five 32-bit values after the two names.
        if (length <= prefix + suffix)
            throw new FormatException("DNS name missing from RDATA.");

        List<byte> result = [.. data.AsSpan(offset, prefix)];
        offset += prefix;
        int names = type == 6 ? 2 : 1;
        for (int i = 0; i < names; i++)
        {
            (string name, int next) = DecodeDnsName(data, offset);
            EncodeDnsName(result, name);
            offset = next;
        }
        if (offset + suffix != end)
            throw new FormatException("Invalid DNS RDATA length.");
        result.AddRange(data.AsSpan(offset, suffix));
        return [.. result];
    }

    /// <summary>
    /// Decodes a DNS name from wire format, handling compression (RFC 1035 section 4.1.4).
    /// </summary>
    private static (string Name, int NewOffset) DecodeDnsName(byte[] data, int offset)
    {
        StringBuilder name = new();
        int originalOffset = offset;
        bool jumped = false;
        int jumpCount = 0;
        int wireLength = 1;
        const int maxJumps = 128; // Prevent infinite loops

        while (true)
        {
            if (offset >= data.Length)
                throw new FormatException("DNS name is missing its root label.");
            byte length = data[offset];

            if (length == 0)
            {
                offset++;
                break;
            }

            // Check for compression pointer (top 2 bits set)
            if ((length & 0xC0) == 0xC0)
            {
                if (offset + 1 >= data.Length)
                    throw new FormatException("DNS name compression pointer truncated.");

                if (++jumpCount > maxJumps)
                    throw new FormatException("DNS name compression loop detected.");

                int pointer = ((length & 0x3F) << 8) | data[offset + 1];
                if (pointer >= offset)
                    throw new FormatException("DNS name compression pointer must point backwards.");
                if (!jumped)
                {
                    originalOffset = offset + 2;
                    jumped = true;
                }
                offset = pointer;
                continue;
            }

            if ((length & 0xC0) != 0)
                throw new FormatException("DNS label has invalid length bits.");

            offset++;
            if (offset + length > data.Length)
                throw new FormatException("DNS label extends beyond message.");
            if (length > 63)
                throw new FormatException("DNS label exceeds 63 octets.");
            wireLength += length + 1;
            if (wireLength > 255)
                throw new FormatException("DNS name exceeds 255 octets.");

            if (name.Length > 0)
                name.Append('.');

            foreach (byte octet in data.AsSpan(offset, length))
            {
                char c = (char)octet;
                if (!char.IsAscii(c))
                    throw new FormatException("Non-ASCII DNS label.");
                if (c is '.' or '\\') name.Append('\\');
                name.Append(char.ToLowerInvariant(c));
            }
            offset += length;
        }

        return (name.ToString(), jumped ? originalOffset : offset);
    }

    /// <summary>
    /// Skips over a DNS name in wire format.
    /// </summary>
    private static int SkipDnsName(byte[] data, int offset)
    {
        while (offset < data.Length)
        {
            byte length = data[offset];

            if (length == 0)
                return offset + 1;

            // Compression pointer
            if ((length & 0xC0) == 0xC0)
                return offset + 2;

            offset += 1 + length;
        }

        throw new FormatException("DNS name extends beyond message.");
    }

    /// <summary>
    /// Formats RDATA based on record type for human-readable output.
    /// </summary>
    private static string FormatRData(ushort type, byte[] rdata)
    {
        return type switch
        {
            1 when rdata.Length == 4 => new IPAddress(rdata).ToString(), // A
            28 when rdata.Length == 16 => new IPAddress(rdata).ToString(), // AAAA
            1 or 28 => throw new FormatException("Invalid address record length."),
            16 => FormatTxtRecord(rdata), // TXT
            37 => FormatCertRecord(rdata), // CERT
            _ => Convert.ToBase64String(rdata)
        };
    }

    /// <summary>
    /// Formats a TXT record (RFC 1035 section 3.3.14).
    /// </summary>
    private static string FormatTxtRecord(byte[] rdata)
    {
        if (rdata.Length == 0)
            throw new FormatException("TXT record must contain at least one string.");

        StringBuilder result = new();
        int offset = 0;

        while (offset < rdata.Length)
        {
            int length = rdata[offset++];
            if (offset + length > rdata.Length)
                throw new FormatException("TXT record string is truncated.");

            if (result.Length > 0)
                result.Append(' ');

            result.Append('"');
            string chunk = Utility.StrictUTF8.GetString(rdata, offset, length);
            foreach (char c in chunk)
            {
                if (c is '\\' or '"')
                    result.Append('\\');
                result.Append(c);
            }
            result.Append('"');
            offset += length;
        }

        return result.ToString();
    }

    /// <summary>
    /// Formats a CERT record (RFC 4398).
    /// </summary>
    private static string FormatCertRecord(byte[] rdata)
    {
        if (rdata.Length < 5)
            throw new FormatException("CERT record header is truncated.");

        ushort certType = BinaryPrimitives.ReadUInt16BigEndian(rdata.AsSpan(0, 2));
        ushort keyTag = BinaryPrimitives.ReadUInt16BigEndian(rdata.AsSpan(2, 2));
        byte algorithm = rdata[4];
        byte[] certData = rdata[5..];

        return $"{certType} {keyTag} {algorithm} {Convert.ToBase64String(certData)}";
    }

    private void EnsureConfigured(bool force = false)
    {
        if (configured && !force)
            return;
        lock (syncRoot)
        {
            if (configured && !force)
                return;
            var dnsSettings = OracleSettings.Default?.Dns ?? throw new InvalidOperationException("DNS settings are not loaded.");
            endpoint = dnsSettings.EndPoint;
            timeout = dnsSettings.Timeout;
            configured = true;
        }
    }

    internal static string BuildQueryName(Uri uri)
    {
        string dnsName = uri.GetComponents(UriComponents.Path, UriFormat.Unescaped).Trim('/').Trim();
        if (HasRootLabel(dnsName))
        {
            dnsName = dnsName[..^1];
            if (HasRootLabel(dnsName))
                throw new FormatException("DNS name contains an empty label.");
        }
        if (string.IsNullOrEmpty(dnsName))
            throw new FormatException("dns: URI must include a dnsname.");
        if (dnsName.Contains('/'))
            throw new FormatException("dnsname must not contain path segments.");
        if (!System.Text.Ascii.IsValid(dnsName))
            throw new FormatException("Use ASCII or Punycode DNS labels.");
        return dnsName.ToLowerInvariant();
    }

    private static bool HasRootLabel(string name)
    {
        if (!name.EndsWith('.')) return false;
        int escapes = 0;
        for (int i = name.Length - 2; i >= 0 && name[i] == '\\'; i--)
            escapes++;
        return escapes % 2 == 0;
    }

    private static NameValueCollection ParseQueryString(string query)
    {
        string normalized = string.IsNullOrEmpty(query)
            ? string.Empty
            : query.TrimStart('?').Replace(';', '&');
        return HttpUtility.ParseQueryString(normalized);
    }

    private static string? GetQueryValue(NameValueCollection? query, string key)
    {
        if (query is null)
            return null;
        foreach (string? existing in query.AllKeys)
        {
            if (existing is null)
                continue;
            if (existing.Equals(key, StringComparison.OrdinalIgnoreCase))
                return query[existing];
        }
        return null;
    }

    private static void ValidateClass(NameValueCollection query)
    {
        string? classRaw = GetQueryValue(query, "class");
        if (string.IsNullOrWhiteSpace(classRaw))
            return;
        classRaw = classRaw.Trim();
        if (classRaw.Equals("IN", StringComparison.OrdinalIgnoreCase) || classRaw == "1")
            return;
        throw new FormatException($"Unsupported DNS class '{classRaw}', only IN is supported.");
    }

    private static int ParseRecordType(NameValueCollection query)
    {
        string? typeRaw = GetQueryValue(query, "type");
        if (string.IsNullOrWhiteSpace(typeRaw))
            return RecordTypeLookup["A"];
        typeRaw = typeRaw.Trim();
        if (int.TryParse(typeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numeric))
        {
            if (numeric < 0 || numeric > ushort.MaxValue)
                throw new FormatException($"Unsupported DNS record type '{typeRaw}'");
            return numeric;
        }
        if (RecordTypeLookup.TryGetValue(typeRaw, out int mapped))
            return mapped;
        throw new FormatException($"Unsupported DNS record type '{typeRaw}'");
    }

    private static string GetRecordTypeLabel(int type)
    {
        if (ReverseRecordTypeLookup.TryGetValue(type, out string? label))
            return label;
        return type.ToString(CultureInfo.InvariantCulture);
    }
}
