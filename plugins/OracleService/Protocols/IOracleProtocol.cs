// Copyright (C) 2015-2026 The Neo Project.
//
// IOracleProtocol.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Network.P2P.Payloads;

namespace Neo.Plugins.OracleService.Protocols;

interface IOracleProtocol : IDisposable
{
    void Configure();
    Task<(OracleResponseCode, string)> ProcessAsync(Uri uri, CancellationToken cancellation);

    async Task<(OracleResponseCode Code, byte[] Data, string LogData)> ProcessBytesAsync(Uri uri, CancellationToken cancellation)
    {
        var (code, data) = await ProcessAsync(uri, cancellation);
        return (code, code == OracleResponseCode.Success ? data?.ToStrictUtf8Bytes() : null, data);
    }

    byte[] Filter(byte[] data, string filterArgs)
        => OracleService.Filter(data?.ToStrictUtf8String(), filterArgs);
}
