# Oracle DNS Protocol

The Oracle plugin resolves RFC 4501 `dns:` URIs through a DNS-over-HTTPS (DoH) gateway. This lets oracle nodes read authoritative DNS data (TXT for DKIM/SPF/DIDs, CERT/TLSA, etc.) without sending plaintext DNS queries.

> **When should I use it?**
> Whenever you need DNS data on-chain and want the request to stay encrypted end-to-end.

## Enable and configure

1. Install or build the `OracleService` plugin and copy `OracleService.json` next to the plugin binary.
2. Add the `Dns` section (defaults shown):

```jsonc
{
  "PluginConfiguration": {
    // ...
    "Dns": {
      "EndPoint": "https://cloudflare-dns.com/dns-query",
      "Timeout": 5000
    }
  }
}
```

- `EndPoint` must point to a DoH resolver that supports [RFC 8484](https://www.rfc-editor.org/rfc/rfc8484.html) with `application/dns-message` format.
- `Timeout` is the maximum milliseconds the oracle will wait for a DoH response before returning `OracleResponseCode.Timeout`.

> You can run your own DoH gateway and point the oracle to it if you need custom trust anchors or strict egress controls.

### RFC 8484 Compliance

This implementation uses the standard `application/dns-message` content type as defined in RFC 8484. DNS queries are sent as POST requests with binary DNS wire format (RFC 1035). Compatible DoH endpoints include:

| Provider | Endpoint |
|----------|----------|
| Cloudflare | `https://cloudflare-dns.com/dns-query` |
| Google | `https://dns.google/dns-query` |
| Quad9 | `https://dns.quad9.net/dns-query` |

Any RFC 8484-compliant DoH server should work with this oracle protocol.

## RFC 4501 URI format

```
dns:[//authority/]domain[?CLASS=class;TYPE=type]
```

- `domain` is the DNS owner name. Use ASCII labels or Punycode for internationalized names. The path is percent-decoded once. Use `%5C.` for a literal dot inside a label.
- `domain` must not include additional path segments; only the owner name belongs here.
- `authority` selects the DoH server at `https://{authority}/dns-query`. Include it in the request so all oracle nodes query the same resolver. If omitted, all operators must configure the same `EndPoint`. Different resolvers can return different answers and prevent consensus.
- `CLASS` is optional and case-insensitive. Only `IN` (`1`) is supported; other classes are rejected.
- `TYPE` is optional and case-insensitive. Use mnemonics (`TXT`, `TLSA`, `CERT`, `A`, `AAAA`, …) or numeric values. Defaults to `A` per RFC 4501.

Query parameters can be separated by `;` (RFC style) or `&`.

Examples:

- `dns:1alhai._domainkey.icloud.com?TYPE=TXT` — DKIM TXT record.
- `dns:simon.example.org?TYPE=CERT` — CERT RDATA is returned as-is (type, key tag, algorithm, base64).
- `dns://dns.google/ftp.example.org?TYPE=A` — uses Google's DoH server (`https://dns.google/dns-query`) instead of the configured endpoint.
- `dns://cloudflare-dns.com/example.org?TYPE=TXT` — uses Cloudflare's DoH server for this specific query.

## Response schema

Successful queries return a NeoVM-serialized **Struct** (use `StdLib.Deserialize(result)` in contracts).

Struct schema:

- `Envelope` (Struct, 3 items): `[Name, Type, Answers]`
- `Answer` (Struct, 4 items): `[Name, Type, Ttl, Data]`

Notes:

- The query and answer names are lowercase. `Answers` includes aliases returned alongside the requested records, sorts by name/type/data, and sets `Ttl` to `0`.
- NS, CNAME, MX, PTR, SOA and SRV data is base64-encoded DNS wire data with all embedded names expanded and lowercased. Numeric fields retain their wire encoding.
- TXT data uses quoted strings separated by spaces, with `\` and `"` inside each chunk escaped as `\\` and `\"`. For example, a record with two chunks is returned as `"first" "second"`, and a single chunk containing `a"b\c` is returned as `"a\"b\\c"`.
- TXT records must contain at least one chunk. Each chunk must be valid UTF-8 and may be empty. Unsupported encodings return `OracleResponseCode.Error`.
- CERT records are returned verbatim in `Answer[3]` (type, key tag, algorithm, base64 payload). Contracts can parse the certificate themselves if needed.
- Invalid A or AAAA lengths and truncated CERT headers return `OracleResponseCode.Error`.
- If the DoH server responds with NXDOMAIN, the oracle returns `OracleResponseCode.NotFound`.
- Results exceeding `OracleResponse.MaxResultSize` yield `OracleResponseCode.ResponseTooLarge`.
- Oracle `filter` is not supported for DNS responses in struct mode; pass an empty filter string.

## Contract usage example

```csharp
public static void RequestAppleDkim()
{
    const string url = "dns://cloudflare-dns.com/1alhai._domainkey.icloud.com?TYPE=TXT";
    Oracle.Request(url, "", nameof(OnOracleCallback), Runtime.CallingScriptHash, 5_00000000);
}

public static void OnOracleCallback(string url, byte[] userData, int code, byte[] result)
{
    if (code != (int)OracleResponseCode.Success) throw new Exception("Oracle query failed");

    // Envelope = [Name, Type, Answers]
    var envelope = (object[])StdLib.Deserialize(result);
    var answers = (object[])envelope[2];

    // Answer = [Name, Type, Ttl, Data]
    foreach (object[] answer in answers)
    {
        if ((string)answer[1] != "TXT") continue;
        // This DKIM example assumes the TXT chunks contain no embedded quotes or backslashes.
        string text = (string)answer[3];
        if (text.Length < 2) continue;
        string dkim = text.Substring(1, text.Length - 2).Replace("\" \"", "");
        Storage.Put(Storage.CurrentContext, "dkim", dkim);
        return;
    }
}
```

Tips:

1. Always set `TYPE` when you need anything other than an A record.
2. Budget enough `gasForResponse` to cover payload size (TXT records are often kilobytes).
3. Validate or fingerprint returned DNS data before trusting it.
4. DNS oracle responses do not support the oracle `filter`; request the record type you need and parse `Answers` in-contract.

## Manual testing

Use the same resolver the oracle will contact to inspect responses:

```bash
printf 'bR4BAAABAAAAAAAABjFhbGhhaQpfZG9tYWlua2V5BmljbG91ZANjb20AABAAAQ==' | \
  base64 -d | \
  curl -s \
    -X POST \
    -H 'accept: application/dns-message' \
    -H 'content-type: application/dns-message' \
    --data-binary @- \
    'https://cloudflare-dns.com/dns-query'
```

Compare the DNS answer content with `Answer[3]` returned by your contract callback (after `StdLib.Deserialize`).
