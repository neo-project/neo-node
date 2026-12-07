// Copyright (C) 2015-2026 The Neo Project.
//
// StateRootProvider.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistributions and use in source and binary forms with or without
// modifications are permitted.

#nullable enable annotations

using Neo.Cryptography;
using Neo.Ledger;

namespace Neo.Plugins.DBFTPlugin.Tests;

/// <summary>
/// The service a node computes the state root with, as the StateService plugin is one. The root of
/// every block is the same fixed value here.
/// </summary>
internal sealed class StateRootProvider : IStateRootProvider
{
    public static readonly UInt256 Root = UInt256.Parse("0x1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef");

    public UInt256? GetStateRoot(uint blockIndex) => Root;
}
