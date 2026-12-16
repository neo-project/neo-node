// Copyright (C) 2015-2026 The Neo Project.
//
// UT_Vote.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.IO;
using Neo.Plugins.StateService.Network;

namespace Neo.Plugins.StateService.Tests;

[TestClass]
public class UT_Vote
{
    [TestMethod]
    public void VoteWithValidSignatureRoundTrips()
    {
        var vote = new Vote { ValidatorIndex = 2, RootIndex = 3, Signature = new byte[Vote.SignatureLength] };

        var result = Serialize(vote).AsSerializable<Vote>();

        Assert.AreEqual(vote.ValidatorIndex, result.ValidatorIndex);
        Assert.AreEqual(vote.RootIndex, result.RootIndex);
        CollectionAssert.AreEqual(vote.Signature.ToArray(), result.Signature.ToArray());
    }

    [TestMethod]
    public void VoteRejectsInvalidSignatureLength()
    {
        foreach (var length in new[] { 0, Vote.SignatureLength - 1, Vote.SignatureLength + 1 })
        {
            var vote = new Vote { ValidatorIndex = 2, RootIndex = 3, Signature = new byte[length] };
            Assert.ThrowsExactly<FormatException>(() => Serialize(vote).AsSerializable<Vote>());
        }
    }

    private static byte[] Serialize(Vote vote)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        ((ISerializable)vote).Serialize(writer);
        return stream.ToArray();
    }
}
