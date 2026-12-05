// Copyright (C) 2015-2026 The Neo Project.
//
// DbftSettings.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Microsoft.Extensions.Configuration;

namespace Neo.Plugins.DBFTPlugin;

public class DbftSettings : IPluginSettings
{
    public string RecoveryLogs { get; }
    public bool IgnoreRecoveryLogs { get; }
    public bool AutoStart { get; }
    public uint MaxBlockSize { get; }
    public long MaxBlockSystemFee { get; }

    public UnhandledExceptionPolicy ExceptionPolicy { get; }

    /// <summary>
    /// Whether the blocks this node produces leave the verification script out of the block witness,
    /// which is allowed once the chain activated the <c>Iara</c> hardfork. The node then takes the
    /// script from the validator set kept by the NEO native contract instead of from the block.
    /// It is on by default: from the activation height on, the blocks this node produces take the
    /// new form without an operator doing anything, as with every hardfork. A node sends a block in
    /// that form only when its own core library accepts it, and carries the script otherwise.
    /// Switch it off to roll back to carrying the script, without any change on chain.
    /// </summary>
    public bool ImplicitBlockWitness { get; }

    public DbftSettings()
    {
        RecoveryLogs = "ConsensusState";
        IgnoreRecoveryLogs = false;
        AutoStart = true;
        MaxBlockSystemFee = 2000000000L;
        ImplicitBlockWitness = true;
        ExceptionPolicy = UnhandledExceptionPolicy.StopNode;
    }

    public DbftSettings(IConfigurationSection section)
    {
        RecoveryLogs = section.GetValue("RecoveryLogs", "ConsensusState");
        IgnoreRecoveryLogs = section.GetValue("IgnoreRecoveryLogs", false);
        AutoStart = section.GetValue("AutoStart", true);
        MaxBlockSize = section.GetValue("MaxBlockSize", 262144u);
        MaxBlockSystemFee = section.GetValue("MaxBlockSystemFee", 2000000000L);
        ImplicitBlockWitness = section.GetValue("ImplicitBlockWitness", true);
        ExceptionPolicy = section.GetValue("UnhandledExceptionPolicy", UnhandledExceptionPolicy.StopNode);
    }
}
