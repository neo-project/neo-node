// Copyright (C) 2015-2026 The Neo Project.
//
// Node.Extension.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.IO;
using Neo.SmartContract;

namespace Neo.Cryptography.MPTTrie;

partial class Node
{
    /// <summary>
    /// The maximum length of a storage key (in nibbles) that can be stored in the trie.
    /// Regular storage keys are id(4) + key(MaxStorageKeySize), but TemporaryStorage
    /// ValidTill records are longer: id(4) + prefix(1) + validTill(8) + contractId(4) + key(MaxStorageKeySize).
    /// </summary>
    public const int MaxKeyLength = (sizeof(int) + sizeof(byte) + sizeof(ulong) + sizeof(int) + ApplicationEngine.MaxStorageKeySize) * 2;
    public ReadOnlyMemory<byte> Key { get; set; } = ReadOnlyMemory<byte>.Empty;

    // Not null when Type is ExtensionNode, null if not ExtensionNode
    internal Node? _next;

    // Not null when Type is ExtensionNode, null if not  ExtensionNode
    public Node? Next
    {
        get => _next;
        set { _next = value; }
    }

    public static Node NewExtension(byte[] key, Node next)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(next);

        if (key.Length == 0) throw new InvalidOperationException(nameof(NewExtension));

        return new Node
        {
            Type = NodeType.ExtensionNode,
            Key = key,
            Next = next,
            Reference = 1,
        };
    }

    protected int ExtensionSize
    {
        get
        {
            if (Next is null)
                throw new InvalidOperationException("ExtensionSize but not extension node");
            return Key.GetVarSize() + Next.SizeAsChild;
        }
    }

    private void SerializeExtension(BinaryWriter writer)
    {
        if (Next is null)
            throw new InvalidOperationException("SerializeExtension but not extension node");
        writer.WriteVarBytes(Key.Span);
        Next.SerializeAsChild(writer);
    }

    private void DeserializeExtension(ref MemoryReader reader, int depth)
    {
        Key = reader.ReadVarMemory();
        var n = new Node();
        n.Deserialize(ref reader, depth + 1);
        Next = n;
    }
}
