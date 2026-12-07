// Copyright (C) 2015-2026 The Neo Project.
//
// ConsensusContext.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

#nullable enable annotations

using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.IO;
using Neo.IO.Caching;
using Neo.Ledger;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.DBFTPlugin.Messages;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;

namespace Neo.Plugins.DBFTPlugin.Consensus;

public sealed partial class ConsensusContext : IDisposable, ISerializable
{
    public record InvalidTxCacheItem(UInt256 Key, HashSet<ECPoint> Value);
    public class InvalidCache(int maxCapacity) : FIFOCache<UInt256, InvalidTxCacheItem>(maxCapacity)
    {
        protected override UInt256 GetKeyForItem(InvalidTxCacheItem item)
        {
            return item.Key;
        }
    }

    /// <summary>
    /// Key for saving consensus state.
    /// </summary>
    private static readonly byte[] ConsensusStateKey = { 0xf4 };

    public Block Block;
    public byte ViewNumber;
    public TimeSpan TimePerBlock;
    public ECPoint[] Validators;
    public int MyIndex;
    public UInt256[] TransactionHashes;
    public Dictionary<UInt256, Transaction> Transactions;
    public ExtensiblePayload[] PreparationPayloads;
    public ExtensiblePayload[] CommitPayloads;
    public ExtensiblePayload[] ChangeViewPayloads;
    public ExtensiblePayload[] LastChangeViewPayloads;
    // LastSeenMessage array stores the height of the last seen message, for each validator.
    // if this node never heard from validator i, LastSeenMessage[i] will be -1.
    public Dictionary<ECPoint, uint> LastSeenMessage { get; private set; }

    /// <summary>
    /// Store all verified unsorted transactions' senders' fee currently in the consensus context.
    /// </summary>
    public TransactionVerificationContext VerificationContext = new();
    public InvalidCache InvalidTransactions;

    public StoreCache Snapshot { get; private set; }
    private ECPoint _myPublicKey;
    private int _witnessSize;
    /// <summary>
    /// The verification script the headers of the chain record for the witness of the block being
    /// produced, or <see langword="null"/> when they record a script hash only, as before the height
    /// the <see cref="Hardfork.HF_Iara"/> is activated on: the witness then has to carry the script.
    /// </summary>
    private byte[]? _witnessScript;
    private readonly NeoSystem neoSystem;
    private readonly DbftSettings dbftSettings;
    private readonly ISigner _signer;
    private readonly IStore store;
    private Dictionary<UInt256, ConsensusMessage> cachedMessages;

    public int F => (Validators.Length - 1) / 3;
    public int M => Validators.Length - F;
    public bool IsPrimary => MyIndex == Block.PrimaryIndex;
    public bool IsBackup => MyIndex >= 0 && MyIndex != Block.PrimaryIndex;
    public bool WatchOnly => MyIndex < 0;
    public Header PrevHeader => NativeContract.Ledger.GetHeader(Snapshot, Block.PrevHash);
    public int CountCommitted => CommitPayloads.Count(p => p != null);
    public int CountFailed
    {
        get
        {
            if (LastSeenMessage == null) return 0;
            return Validators.Count(p => !LastSeenMessage.TryGetValue(p, out var value) || value < (Block.Index - 1));
        }
    }
    public bool ValidatorsChanged
    {
        get
        {
            if (NativeContract.Ledger.CurrentIndex(Snapshot) == 0) return false;
            UInt256 hash = NativeContract.Ledger.CurrentHash(Snapshot);
            TrimmedBlock currentBlock = NativeContract.Ledger.GetTrimmedBlock(Snapshot, hash);
            TrimmedBlock previousBlock = NativeContract.Ledger.GetTrimmedBlock(Snapshot, currentBlock.Header.PrevHash);
            return Header.GetNextConsensusHash(Snapshot, currentBlock) != Header.GetNextConsensusHash(Snapshot, previousBlock);
        }
    }

    #region Consensus States
    public bool RequestSentOrReceived => PreparationPayloads[Block.PrimaryIndex] != null;
    public bool ResponseSent => !WatchOnly && PreparationPayloads[MyIndex] != null;
    public bool CommitSent => !WatchOnly && CommitPayloads[MyIndex] != null;
    public bool BlockSent => Block.Transactions != null;
    public bool ViewChanging => !WatchOnly && GetMessage<ChangeView>(ChangeViewPayloads[MyIndex])?.NewViewNumber > ViewNumber;
    // NotAcceptingPayloadsDueToViewChanging imposes nodes to not accept some payloads if View is Changing,
    // i.e: OnTransaction function will not process any transaction; OnPrepareRequestReceived will also return;
    // as well as OnPrepareResponseReceived and also similar logic for recovering.
    // On the other hand, if more than MoreThanFNodesCommittedOrLost is true, we keep accepting those payloads.
    // This helps the node to still commit, even while almost changing view.
    public bool NotAcceptingPayloadsDueToViewChanging => ViewChanging && !MoreThanFNodesCommittedOrLost;
    // A possible attack can happen if the last node to commit is malicious and either sends change view after his
    // commit to stall nodes in a higher view, or if he refuses to send recovery messages. In addition, if a node
    // asking change views loses network or crashes and comes back when nodes are committed in more than one higher
    // numbered view, it is possible for the node accepting recovery to commit in any of the higher views, thus
    // potentially splitting nodes among views and stalling the network.
    public bool MoreThanFNodesCommittedOrLost => (CountCommitted + CountFailed) > F;
    #endregion

    public int Size => throw new NotImplementedException();

    public ConsensusContext(NeoSystem neoSystem, DbftSettings settings, ISigner signer)
    {
        _signer = signer;
        this.neoSystem = neoSystem;
        dbftSettings = settings;
        // Reserve room for a full ChangeView message in addition to mempool rejection entries.
        InvalidTransactions = new InvalidCache(checked(neoSystem.Settings.MemoryPoolMaxTransactions + ushort.MaxValue));

        if (dbftSettings.IgnoreRecoveryLogs == false)
        {
            // Get path from plugin's own configuration, optionally combined with base path from config.json
            var networkId = neoSystem.Settings.Network.ToString("X8");
            // DBFTPlugin default path format: "ConsensusState" or "ConsensusState_{0}"
            string defaultPath = settings.RecoveryLogs.Contains("{0}") ? settings.RecoveryLogs : $"{settings.RecoveryLogs}_{{0}}";
            var pluginPath = string.Format(defaultPath, networkId);
            var path = PluginHelper.ApplyUnifiedStoragePath(pluginPath);
            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(fullPath);
            store = neoSystem.LoadStore(fullPath);
        }
    }

    /// <summary>
    /// Whether the witness of the block being produced can leave its verification script out: the
    /// block is of version 1, so its header records the script of the consensus nodes of the next
    /// block, and the headers of the chain record the script of its own witness as well. The witness
    /// is then verified with that script, and the script no longer has to travel in the block.
    /// </summary>
    public bool LeavesVerificationScriptOut => Block.Header.Version > 0 && _witnessScript is not null;

    /// <summary>
    /// Whether the header of the block being produced is complete. A header of version 1 records the
    /// root of the state the block before it leaves, and a node that does not compute the root can
    /// neither propose such a block nor sign it: it stays out of the round instead. A header of
    /// version 0 has no such field and is always complete.
    /// </summary>
    public bool HasPrevStateRoot => Block.Header.Version == 0 || Block.Header.PrevStateRoot is not null;

    /// <summary>
    /// The next consensus of the block being produced: the m-of-n verification script of the consensus
    /// nodes of the next block. A header of version 1 records it as it is, unless the header before it
    /// records the very same script, in which case it is left out. A header of version 0 records the
    /// script hash of it, as it has no room for the script.
    /// </summary>
    /// <param name="version">The version of the header of the block.</param>
    /// <param name="prevHash">The hash of the block the header follows.</param>
    /// <param name="nextValidators">The consensus nodes of the next block.</param>
    /// <returns>The value of <see cref="Header.NextConsensus"/> of the block.</returns>
    private byte[] CreateNextConsensus(uint version, UInt256 prevHash, ECPoint[] nextValidators)
    {
        if (version == 0)
            return Contract.GetBFTAddress(nextValidators).ToArray();

        int m = nextValidators.Length - (nextValidators.Length - 1) / 3;
        byte[] script = Contract.CreateMultiSigContract(m, nextValidators).Script;
        TrimmedBlock parent = NativeContract.Ledger.GetTrimmedBlock(Snapshot, prevHash);
        // The first header of version 1 has to record the script: the header before it is of version 0.
        byte[]? recorded = parent is null ? null : Header.GetNextConsensusScript(Snapshot, parent);
        return recorded is not null && recorded.AsSpan().SequenceEqual(script) ? [] : script;
    }

    /// <summary>
    /// Verifies the witness of <paramref name="block"/> the way this node verifies the witness of a
    /// block it receives, against the state of the parent block. It is the check the producer runs
    /// before it sends a block: a form that the node itself would not accept is never sent.
    /// </summary>
    /// <param name="block">The block whose witness is checked.</param>
    /// <returns><see langword="true"/> if the node accepts the witness; otherwise, <see langword="false"/>.</returns>
    private bool IsWitnessAccepted(Block block)
    {
        return block.Header.VerifyWitnesses(neoSystem.Settings, Snapshot, 3_00000000L, capGas: false);
    }

    public Block CreateBlock()
    {
        EnsureHeader();
        var contract = Contract.CreateMultiSigContract(M, Validators);
        var sc = new ContractParametersContext(neoSystem.StoreView, Block.Header, neoSystem.Settings.Network);
        for (int i = 0, j = 0; i < Validators.Length && j < M; i++)
        {
            if (GetMessage(CommitPayloads[i])?.ViewNumber != ViewNumber) continue;
            sc.AddSignature(contract, Validators[i], GetMessage<Commit>(CommitPayloads[i]).Signature.ToArray());
            j++;
        }
        Block.Header.Witness = sc.GetWitnesses()[0];
        Block.Transactions = TransactionHashes.Select(p => Transactions[p]).ToArray();
        if (LeavesVerificationScriptOut) Block.Header.Witness = WithoutVerificationScript(Block);
        return Block;
    }

    /// <summary>
    /// Takes the verification script out of the witness of <paramref name="block"/> and checks the
    /// result with <see cref="IsWitnessAccepted"/>. The signatures are kept exactly as they are, and
    /// as the block hash does not cover the witness, the result is the same block in another form.
    /// </summary>
    /// <returns>The witness without the script, or the witness of <paramref name="block"/> unchanged
    /// when this node does not accept the block in that form.</returns>
    private Witness WithoutVerificationScript(Block block)
    {
        Witness explicitWitness = block.Header.Witness;
        Witness implicitWitness = new()
        {
            InvocationScript = explicitWitness.InvocationScript,
            VerificationScript = ReadOnlyMemory<byte>.Empty
        };
        block.Header.Witness = implicitWitness;
        if (IsWitnessAccepted(block))
        {
            DBFTPlugin.PluginLogger?.Information("Block {Index}: sent without the verification script, it is taken from the headers of the chain instead", block.Index);
            return implicitWitness;
        }

        // Nothing is sent that this node would reject itself. Carrying the script is always allowed, so
        // the block goes out in that form instead and the round does not have to fail over it.
        DBFTPlugin.PluginLogger?.Warning("Block {Index}: this node does not accept the witness without a verification script, sending the block with the script", block.Index);
        return explicitWitness;
    }

    public ExtensiblePayload CreatePayload(ConsensusMessage message, ReadOnlyMemory<byte> invocationScript = default)
    {
        var payload = new ExtensiblePayload
        {
            Category = "dBFT",
            ValidBlockStart = 0,
            ValidBlockEnd = message.BlockIndex,
            Sender = GetSender(message.ValidatorIndex),
            Data = message.ToArray(),
            Witness = invocationScript.IsEmpty ? null : new Witness
            {
                InvocationScript = invocationScript,
                VerificationScript = Contract.CreateSignatureRedeemScript(Validators[message.ValidatorIndex])
            }
        };
        cachedMessages.TryAdd(payload.Hash, message);
        return payload;
    }

    public void Dispose()
    {
        Snapshot?.Dispose();
    }

    public Block EnsureHeader()
    {
        if (TransactionHashes == null) return null;
        Block.Header.MerkleRoot ??= MerkleTree.ComputeRoot(TransactionHashes);
        return Block;
    }

    public bool Load()
    {
        if (store is null || !store.TryGet(ConsensusStateKey, out var data) || data.Length == 0)
            return false;

        MemoryReader reader = new(data);
        try
        {
            Deserialize(ref reader);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Exception exception)
        {
            DBFTPlugin.PluginLogger?.Information("Error loading consensus context {Exception}", exception.ToString());
            return false;
        }
        return true;
    }

    public void Reset(byte viewNumber)
    {
        if (viewNumber == 0)
        {
            Snapshot?.Dispose();
            Snapshot = neoSystem.GetSnapshotCache();
            uint height = NativeContract.Ledger.CurrentIndex(Snapshot);
            UInt256 prevHash = NativeContract.Ledger.CurrentHash(Snapshot);
            TrimmedBlock parent = NativeContract.Ledger.GetTrimmedBlock(Snapshot, prevHash);
            _witnessScript = parent is null ? null : Header.GetNextConsensusScript(Snapshot, parent);
            uint index = height + 1;
            uint version = PolicyContract.IsHardforkEnabled(neoSystem.Settings, Snapshot, Hardfork.HF_Iara, index) ? 1u : 0u;
            Block = new Block
            {
                Header = new Header
                {
                    PrevHash = prevHash,
                    MerkleRoot = null!,
                    Index = index,
                    Version = version,
                    NextConsensus = CreateNextConsensus(version, prevHash,
                        NeoToken.ShouldRefreshCommittee(index, neoSystem.Settings.CommitteeMembersCount) ?
                        NativeContract.NEO.ComputeNextBlockValidators(Snapshot, neoSystem.Settings) :
                        NativeContract.NEO.GetNextBlockValidators(Snapshot, neoSystem.Settings.ValidatorsCount)),
                    // The root of the state the block before leaves, as this node computes it. A node that
                    // does not compute the root gets null and can neither propose nor sign a block.
                    PrevStateRoot = version > 0 ? neoSystem.GetService<IStateRootProvider>()?.GetStateRoot(height) : null,
                    Witness = null!
                },
                Transactions = null!
            };
            TimePerBlock = neoSystem.GetTimePerBlock();
            var pv = Validators;
            Validators = NativeContract.NEO.GetNextBlockValidators(Snapshot, neoSystem.Settings.ValidatorsCount);
            if (_witnessSize == 0 || (pv != null && pv.Length != Validators.Length))
            {
                // Compute the expected size of the witness. It is the size of the witness that carries
                // the script, whether or not the witness then leaves the script out: every node estimates
                // the block with the same number.
                using ScriptBuilder sb = new(65 * M + 34 * Validators.Length + 64); // 64 is extra space
                var buf = new byte[64];
                for (int x = 0; x < M; x++)
                {
                    sb.EmitPush(buf);
                }
                _witnessSize = new Witness
                {
                    InvocationScript = sb.ToArray(),
                    VerificationScript = Contract.CreateMultiSigRedeemScript(M, Validators)
                }.Size;
            }
            MyIndex = -1;
            ChangeViewPayloads = new ExtensiblePayload[Validators.Length];
            LastChangeViewPayloads = new ExtensiblePayload[Validators.Length];
            CommitPayloads = new ExtensiblePayload[Validators.Length];
            if (ValidatorsChanged || LastSeenMessage is null)
            {
                var previous_last_seen_message = LastSeenMessage;
                LastSeenMessage = new Dictionary<ECPoint, uint>();
                foreach (var validator in Validators)
                {
                    if (previous_last_seen_message != null && previous_last_seen_message.TryGetValue(validator, out var value))
                        LastSeenMessage[validator] = value;
                    else
                        LastSeenMessage[validator] = height;
                }
            }

            _myPublicKey = null;
            for (int i = 0; i < Validators.Length; i++)
            {
                // ContainsKeyPair may be called multiple times
                if (!_signer.ContainsSignable(Validators[i])) continue;
                MyIndex = i;
                _myPublicKey = Validators[MyIndex];
                break;
            }
            cachedMessages = new Dictionary<UInt256, ConsensusMessage>();
        }
        else
        {
            for (int i = 0; i < LastChangeViewPayloads.Length; i++)
                if (GetMessage<ChangeView>(ChangeViewPayloads[i])?.NewViewNumber >= viewNumber)
                    LastChangeViewPayloads[i] = ChangeViewPayloads[i];
                else
                    LastChangeViewPayloads[i] = null;
        }
        ViewNumber = viewNumber;
        Block.Header.PrimaryIndex = GetPrimaryIndex(viewNumber);
        Block.Header.MerkleRoot = null;
        Block.Header.Timestamp = 0;
        Block.Header.Nonce = 0;
        Block.Transactions = null;
        TransactionHashes = null;
        PreparationPayloads = new ExtensiblePayload[Validators.Length];
        if (MyIndex >= 0) LastSeenMessage[Validators[MyIndex]] = Block.Index;
    }

    public void Save()
    {
        store?.PutSync(ConsensusStateKey, this.ToArray());
    }

    public void Deserialize(ref MemoryReader reader)
    {
        Reset(0);

        var blockVersion = reader.ReadUInt32();
        if (blockVersion != Block.Version)
            throw new FormatException($"Invalid block version: {blockVersion}/{Block.Version}");

        if (reader.ReadUInt32() != Block.Index) throw new InvalidOperationException();
        Block.Header.Timestamp = reader.ReadUInt64();
        Block.Header.Nonce = reader.ReadUInt64();
        Block.Header.PrimaryIndex = reader.ReadByte();
        Block.Header.NextConsensus = reader.ReadVarMemory(Header.MaxNextConsensusSize).ToArray();
        if (Block.Version > 0)
        {
            UInt256 stored = reader.ReadSerializable<UInt256>();
            Block.Header.PrevStateRoot = stored == UInt256.Zero ? null : stored;
        }
        ViewNumber = reader.ReadByte();
        TransactionHashes = reader.ReadSerializableArray<UInt256>(ushort.MaxValue);
        Transaction[] transactions = reader.ReadSerializableArray<Transaction>(ushort.MaxValue);
        PreparationPayloads = reader.ReadNullableArray<ExtensiblePayload>(neoSystem.Settings.ValidatorsCount);
        CommitPayloads = reader.ReadNullableArray<ExtensiblePayload>(neoSystem.Settings.ValidatorsCount);
        ChangeViewPayloads = reader.ReadNullableArray<ExtensiblePayload>(neoSystem.Settings.ValidatorsCount);
        LastChangeViewPayloads = reader.ReadNullableArray<ExtensiblePayload>(neoSystem.Settings.ValidatorsCount);
        if (TransactionHashes.Length == 0 && !RequestSentOrReceived)
            TransactionHashes = null;
        Transactions = transactions.Length == 0 && !RequestSentOrReceived ? null : transactions.ToDictionary(p => p.Hash);
        VerificationContext = new TransactionVerificationContext();
        if (Transactions != null)
        {
            foreach (Transaction tx in Transactions.Values)
                VerificationContext.AddTransaction(tx);
        }
    }

    public void Serialize(BinaryWriter writer)
    {
        writer.Write(Block.Version);
        writer.Write(Block.Index);
        writer.Write(Block.Timestamp);
        writer.Write(Block.Nonce);
        writer.Write(Block.PrimaryIndex);
        writer.WriteVarBytes(Block.NextConsensus);
        // The root the round agreed on, or zero when the node that saved the context had none.
        if (Block.Version > 0)
            writer.Write(Block.Header.PrevStateRoot ?? UInt256.Zero);
        writer.Write(ViewNumber);
        writer.Write(TransactionHashes ?? Array.Empty<UInt256>());
        writer.Write(Transactions?.Values.ToArray() ?? Array.Empty<Transaction>());
        writer.WriteNullableArray(PreparationPayloads);
        writer.WriteNullableArray(CommitPayloads);
        writer.WriteNullableArray(ChangeViewPayloads);
        writer.WriteNullableArray(LastChangeViewPayloads);
    }
}
