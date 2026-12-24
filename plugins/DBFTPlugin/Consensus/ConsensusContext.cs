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

using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.IO;
using Neo.IO.Caching;
using Neo.Ledger;
using Neo.Network.P2P;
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
    private int _witnessSizeWithoutScript;
    /// <summary>
    /// Whether the witness of the block being produced has to carry its verification script. A version 0
    /// block always carries it. A version 1 block carries it when it is the first one of the chain, or
    /// when it is the first one signed by a new validator set: the consensus nodes of the block before it
    /// are not the ones of the block before that. Every other version 1 block leaves it out, and the
    /// headers of the chain carry the script for its witness instead. The headers that decide it do not
    /// change while the block is being built, so it is read once, when the context is reset for the height.
    /// </summary>
    private bool _carriesVerificationScript = true;
    // Whether blocks are of version 1 from the height being built on. A hardfork stays enabled once it
    // is, so it is checked only until it is found enabled; starting the plugin resets this.
    private bool _iaraEnabled;
    private readonly NeoSystem neoSystem;
    private readonly DbftSettings dbftSettings;
    private readonly ISigner _signer;
    private readonly IStore store;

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
            return currentBlock.Header.NextConsensus != previousBlock.Header.NextConsensus;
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
    /// Reads from the ledger whether the witness of the block being produced has to carry its verification
    /// script, the way <see cref="_carriesVerificationScript"/> describes it: the script can be left out
    /// when the last header that carries one carries the script this block needs. Called once per height, by
    /// <see cref="Reset(byte)"/>, so that the size estimate and the block creation do not read the ledger
    /// and deserialize headers over and over.
    /// </summary>
    private bool ReadCarriesVerificationScript()
    {
        if (Block.Header.Version == 0) return true;
        Header prev = NativeContract.Ledger.GetHeader(Snapshot, Block.Header.PrevHash);
        if (prev is null || prev.Version == 0) return true;
        var lastWithScript = NativeContract.Ledger.GetLastHeaderWithScript(Snapshot);
        return lastWithScript is null || lastWithScript.Witness.VerificationScript.Span.ToScriptHash() != prev.NextConsensus;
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
        if (!_carriesVerificationScript)
        {
            // The script is the one the headers of the chain carry for this block. The hash of the block
            // does not cover the witness, so it is the same block in another form.
            Block.Header.Witness.VerificationScript = ReadOnlyMemory<byte>.Empty;
        }
        return Block;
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
        cachedMessages.Add(payload, message);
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

    /// <summary>
    /// Discards PrepareResponses received before the PrepareRequest that do not reference it.
    /// </summary>
    public void ReconcilePreResponsePayload(ExtensiblePayload prepareRequest)
    {
        for (int i = 0; i < PreparationPayloads.Length; i++)
        {
            if (i == Block.PrimaryIndex || PreparationPayloads[i] == null) continue;
            if (!GetMessage<PrepareResponse>(PreparationPayloads[i]).PreparationHash.Equals(prepareRequest.Hash))
                PreparationPayloads[i] = null;
        }
    }

    /// <summary>
    /// Discards current-view Commits received before the header was known whose signature does not match it.
    /// Requires the header to be defined (<see cref="EnsureHeader"/> not null).
    /// </summary>
    public void ReconcilePreCommitPayload()
    {
        byte[] hashData = EnsureHeader().GetSignData(neoSystem.Settings.Network);
        for (int i = 0; i < CommitPayloads.Length; i++)
        {
            if (GetMessage(CommitPayloads[i])?.ViewNumber != ViewNumber) continue;
            if (!Crypto.VerifySignature(hashData, GetMessage<Commit>(CommitPayloads[i]).Signature.Span, Validators[i]))
                CommitPayloads[i] = null;
        }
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
            if (!_iaraEnabled)
                _iaraEnabled = PolicyContract.IsHardforkEnabled(neoSystem.Settings, Snapshot, Hardfork.HF_Iara, height + 1);
            Block = new Block
            {
                Header = new Header
                {
                    Version = _iaraEnabled ? 1u : 0u,
                    PrevHash = NativeContract.Ledger.CurrentHash(Snapshot),
                    MerkleRoot = null!,
                    Index = height + 1,
                    NextConsensus = Contract.GetBFTAddress(
                        NeoToken.ShouldRefreshCommittee(height + 1, neoSystem.Settings.CommitteeMembersCount) ?
                        NativeContract.NEO.ComputeNextBlockValidators(Snapshot, neoSystem.Settings) :
                        NativeContract.NEO.GetNextBlockValidators(Snapshot, neoSystem.Settings.ValidatorsCount)),
                    Witness = null!
                },
                Transactions = null!
            };
            _carriesVerificationScript = ReadCarriesVerificationScript();
            TimePerBlock = neoSystem.GetTimePerBlock();
            var pv = Validators;
            Validators = NativeContract.NEO.GetNextBlockValidators(Snapshot, neoSystem.Settings.ValidatorsCount);
            if (_witnessSize == 0 || (pv != null && pv.Length != Validators.Length))
            {
                // Compute the expected size of the witness, with and without its verification script:
                // a version 1 block leaves the script out when the consensus nodes are the ones of the
                // block before it, and the size the consensus expects has to follow the form.
                using ScriptBuilder sb = new(65 * M + 34 * Validators.Length + 64); // 64 is extra space
                var buf = new byte[64];
                for (int x = 0; x < M; x++)
                {
                    sb.EmitPush(buf);
                }
                var invocation = sb.ToArray();
                _witnessSize = new Witness
                {
                    InvocationScript = invocation,
                    VerificationScript = Contract.CreateMultiSigRedeemScript(M, Validators)
                }.Size;
                _witnessSizeWithoutScript = new Witness
                {
                    InvocationScript = invocation,
                    VerificationScript = ReadOnlyMemory<byte>.Empty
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
        }
        else
        {
            for (int i = 0; i < LastChangeViewPayloads.Length; i++)
                if (GetMessage<ChangeView>(ChangeViewPayloads[i])?.NewViewNumber >= viewNumber)
                    LastChangeViewPayloads[i] = ChangeViewPayloads[i];
                else
                    LastChangeViewPayloads[i] = null;
        }
        cachedMessages = new();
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
        Block.Header.NextConsensus = reader.ReadSerializable<UInt160>();
        if (Block.NextConsensus.Equals(UInt160.Zero))
            Block.Header.NextConsensus = null;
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
        writer.Write(Block.NextConsensus ?? UInt160.Zero);
        writer.Write(ViewNumber);
        writer.Write(TransactionHashes ?? Array.Empty<UInt256>());
        writer.Write(Transactions?.Values.ToArray() ?? Array.Empty<Transaction>());
        writer.WriteNullableArray(PreparationPayloads);
        writer.WriteNullableArray(CommitPayloads);
        writer.WriteNullableArray(ChangeViewPayloads);
        writer.WriteNullableArray(LastChangeViewPayloads);
    }
}
