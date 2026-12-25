// Copyright (C) 2015-2026 The Neo Project.
//
// ConsensusService.OnMessage.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Akka.Actor;
using Neo.Cryptography;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.Ledger;
using Neo.Network.P2P;
using Neo.Network.P2P.Payloads;
using Neo.Plugins.DBFTPlugin.Messages;
using Neo.Plugins.DBFTPlugin.Types;
using Neo.SmartContract;
using Neo.SmartContract.Native;

namespace Neo.Plugins.DBFTPlugin.Consensus;

partial class ConsensusService
{
    private void OnConsensusPayload(ExtensiblePayload payload)
    {
        if (context.BlockSent) return;
        if (!ConsensusMessage.TryReadHeader(payload.Data, out uint blockIndex, out byte validatorIndex)) return;
        if (blockIndex != context.Block.Index)
        {
            if (context.Block.Index < blockIndex)
            {
                DBFTPlugin.PluginLogger?.Warning("Chain is behind: expected={Expected} current={Current}", blockIndex, context.Block.Index - 1);
            }
            return;
        }
        // RecoveryMessage compacts signatures but rebuilds this envelope with the canonical range.
        // Accepting another range would make the original witness unverifiable on recovery.
        if (payload.ValidBlockStart != 0 || payload.ValidBlockEnd != blockIndex)
        {
            DBFTPlugin.PluginLogger?.Warning("Invalid consensus payload validity range: start={ValidBlockStart} end={ValidBlockEnd} expectedEnd={ExpectedEnd}",
                payload.ValidBlockStart, payload.ValidBlockEnd, blockIndex);
            return;
        }
        if (validatorIndex >= context.Validators.Length) return;
        if (payload.Sender != Contract.CreateSignatureRedeemScript(context.Validators[validatorIndex]).ToScriptHash()) return;

        ConsensusMessage message;
        try
        {
            // Network ingress bypasses the cache; retained envelopes are cached lazily by the context.
            message = ConsensusMessage.DeserializeFrom(payload.Data);
        }
        catch (Exception ex)
        {
            DBFTPlugin.PluginLogger?.Information("Error deserializing message {Exception}", ex.ToString());
            return;
        }

        if (!message.Verify(neoSystem.Settings)
            || message.BlockIndex != blockIndex
            || message.ValidatorIndex != validatorIndex) return;
        context.LastSeenMessage[context.Validators[message.ValidatorIndex]] = message.BlockIndex;
        switch (message)
        {
            case PrepareRequest request:
                OnPrepareRequestReceived(payload, request);
                break;
            case PrepareResponse response:
                OnPrepareResponseReceived(payload, response);
                break;
            case ChangeView view:
                OnChangeViewReceived(payload, view);
                break;
            case Commit commit:
                OnCommitReceived(payload, commit);
                break;
            case RecoveryRequest request:
                OnRecoveryRequestReceived(payload, request);
                break;
            case RecoveryMessage recovery:
                OnRecoveryMessageReceived(recovery);
                break;
        }
    }

    private void OnPrepareRequestReceived(ExtensiblePayload payload, PrepareRequest message)
    {
        if (context.RequestSentOrReceived || context.NotAcceptingPayloadsDueToViewChanging) return;
        if (message.ValidatorIndex != context.Block.PrimaryIndex || message.ViewNumber != context.ViewNumber) return;
        if (message.Version != context.Block.Version)
        {
            DBFTPlugin.PluginLogger?.Warning("Invalid request: invalid version: {Version}", message.Version);
            RequestChangeView(ChangeViewReason.BlockRejectedByPolicy);
            return;
        }
        if (message.PrevHash != context.Block.PrevHash)
        {
            DBFTPlugin.PluginLogger?.Warning("Invalid request: invalid previous block hash: {PrevHash}", message.PrevHash);
            RequestChangeView(ChangeViewReason.BlockRejectedByPolicy);
            return;
        }
        if (message.TransactionHashes.Length > neoSystem.Settings.MaxTransactionsPerBlock)
        {
            DBFTPlugin.PluginLogger?.Warning("Invalid request: max transactions count increased: {TxCount}", message.TransactionHashes.Length);
            RequestChangeView(ChangeViewReason.BlockRejectedByPolicy);
            return;
        }

        DBFTPlugin.PluginLogger?.Information("OnPrepareRequestReceived: height={BlockIndex} view={ViewNumber} index={ValidatorIndex} tx={TransactionHashesLength}",
            message.BlockIndex, message.ViewNumber, message.ValidatorIndex, message.TransactionHashes.Length);
        if (message.Timestamp <= context.PrevHeader.Timestamp
            || message.Timestamp > TimeProvider.Current.UtcNow.AddMilliseconds(8 * context.TimePerBlock.TotalMilliseconds).ToTimestampMS())
        {
            DBFTPlugin.PluginLogger?.Warning("Timestamp incorrect: {Timestamp}", message.Timestamp);
            RequestChangeView(ChangeViewReason.BlockRejectedByPolicy);
            return;
        }

        if (message.TransactionHashes.Any(p => NativeContract.Ledger.ContainsTransaction(context.Snapshot, p)))
        {
            DBFTPlugin.PluginLogger?.Warning("Invalid request: transaction already exists");
            RequestChangeView(ChangeViewReason.BlockRejectedByPolicy);
            return;
        }

        // Timeout extension: prepare request has been received with success
        // around 2*15/M=30.0/5 ~ 40% block time (for M=5)
        ExtendTimerByFactor(2);

        prepareRequestReceivedTime = TimeProvider.Current.UtcNow;
        prepareRequestReceivedBlockIndex = message.BlockIndex;

        context.Block.Header.Timestamp = message.Timestamp;
        context.Block.Header.Nonce = message.Nonce;
        context.TransactionHashes = message.TransactionHashes;

        context.Transactions = new Dictionary<UInt256, Transaction>();
        context.VerificationContext = new TransactionVerificationContext();
        ReconcilePreProposalPayloads(payload);
        ProcessPrepareRequestTransactions();
    }

    private void ProcessPrepareRequestTransactions()
    {
        if (context.TransactionHashes.Length == 0)
        {
            // There are no tx so we should act like if all the transactions were filled
            CheckPrepareResponse();
            return;
        }

        Dictionary<UInt256, Transaction> mempoolVerified = neoSystem.MemPool.GetVerifiedTransactions().ToDictionary(p => p.Hash);
        var unverified = new List<Transaction>();
        var mtb = neoSystem.GetMaxTraceableBlocks();
        foreach (UInt256 hash in context.TransactionHashes)
        {
            if (mempoolVerified.TryGetValue(hash, out Transaction tx))
            {
                if (NativeContract.Ledger.ContainsConflictHash(context.Snapshot, hash, tx.Signers.Select(s => s.Account), mtb))
                {
                    DBFTPlugin.PluginLogger?.Warning("Invalid request: transaction has on-chain conflict");
                    RequestChangeView(ChangeViewReason.TxRejectedByPolicy, tx.Hash);
                    return;
                }

                if (!AddTransaction(tx, false))
                    return;
            }
            else
            {
                if (neoSystem.MemPool.TryGetValue(hash, out tx))
                {
                    if (NativeContract.Ledger.ContainsConflictHash(context.Snapshot, hash, tx.Signers.Select(s => s.Account), mtb))
                    {
                        DBFTPlugin.PluginLogger?.Warning("Invalid request: transaction has on-chain conflict");
                        RequestChangeView(ChangeViewReason.TxRejectedByPolicy, tx.Hash);
                        return;
                    }
                    unverified.Add(tx);
                }
            }
        }

        foreach (Transaction tx in unverified)
        {
            if (!AddTransaction(tx, true))
                return;
        }
        if (context.Transactions.Count < context.TransactionHashes.Length)
        {
            UInt256[] hashes = context.TransactionHashes.Where(i => !context.Transactions.ContainsKey(i)).ToArray();
            taskManager.Tell(new TaskManager.RestartTasks(InvPayload.Create(InventoryType.TX, hashes)));
        }
    }

    private bool TrySwitchToQuorumPrepareRequestFromRecovery(RecoveryMessage message, out int validResponses, out int totalResponses)
    {
        validResponses = 0;
        totalResponses = 0;

        if (context.CommitSent || context.ViewChanging || context.IsPrimary)
            return false;

        ExtensiblePayload currentPrimaryPayload = context.PreparationPayloads[context.Block.PrimaryIndex];
        if (currentPrimaryPayload is null)
            return false;

        ExtensiblePayload candidatePayload = message.GetPrepareRequestPayload(context);
        if (candidatePayload is null || candidatePayload.Hash.Equals(currentPrimaryPayload.Hash))
            return false;

        PrepareRequest candidateRequest = context.GetMessage<PrepareRequest>(candidatePayload);
        if (candidateRequest is null || !candidateRequest.Verify(neoSystem.Settings))
            return false;
        if (candidateRequest.BlockIndex != context.Block.Index
            || candidateRequest.ViewNumber != context.ViewNumber
            || candidateRequest.ValidatorIndex != context.Block.PrimaryIndex)
            return false;
        if (candidatePayload.Sender != context.GetSender(candidateRequest.ValidatorIndex))
            return false;

        if (candidateRequest.Version != context.Block.Version
            || candidateRequest.PrevHash != context.Block.PrevHash
            || candidateRequest.TransactionHashes.Length > neoSystem.Settings.MaxTransactionsPerBlock
            || candidateRequest.Timestamp <= context.PrevHeader.Timestamp
            || candidateRequest.Timestamp > TimeProvider.Current.UtcNow.AddMilliseconds(8 * context.TimePerBlock.TotalMilliseconds).ToTimestampMS()
            || candidateRequest.TransactionHashes.Any(p => NativeContract.Ledger.ContainsTransaction(context.Snapshot, p)))
            return false;

        if (!ReverifyPayload(candidatePayload))
            return false;

        ExtensiblePayload[] candidateResponsePayloads = message.GetPrepareResponsePayloads(context, candidatePayload.Hash);
        totalResponses = candidateResponsePayloads.Length;
        if (candidateResponsePayloads.Length + 1 < context.M)
            return false;

        var verifiedPreparations = new ExtensiblePayload[context.Validators.Length];
        verifiedPreparations[context.Block.PrimaryIndex] = candidatePayload;
        int verifiedCount = 1;

        foreach (ExtensiblePayload responsePayload in candidateResponsePayloads)
        {
            if (context.GetMessage(responsePayload) is not PrepareResponse response) continue;
            if (!response.Verify(neoSystem.Settings)) continue;
            if (response.BlockIndex != context.Block.Index
                || response.ViewNumber != context.ViewNumber
                || response.ValidatorIndex == context.Block.PrimaryIndex
                || response.ValidatorIndex >= context.Validators.Length)
                continue;
            if (!response.PreparationHash.Equals(candidatePayload.Hash)) continue;
            if (responsePayload.Sender != context.GetSender(response.ValidatorIndex)) continue;
            if (verifiedPreparations[response.ValidatorIndex] != null) continue;
            if (!ReverifyPayload(responsePayload)) continue;

            verifiedPreparations[response.ValidatorIndex] = responsePayload;
            verifiedCount++;
            validResponses++;
        }

        if (verifiedCount < context.M)
            return false;

        DBFTPlugin.PluginLogger?.Warning("Switching conflicting PrepareRequest from recovery quorum: height={BlockIndex} view={ViewNumber} oldHash={OldHash} newHash={NewHash} preparations={VerifiedCount}",
            context.Block.Index, context.ViewNumber, currentPrimaryPayload.Hash, candidatePayload.Hash, verifiedCount);

        for (int i = 0; i < verifiedPreparations.Length; i++)
        {
            if (verifiedPreparations[i] != null)
                context.LastSeenMessage[context.Validators[i]] = context.Block.Index;
        }

        if (context.ResponseSent)
            prepareResponseSentRound = (context.Block.Index, context.ViewNumber);

        context.Block.Header.MerkleRoot = null;
        context.Block.Header.Timestamp = candidateRequest.Timestamp;
        context.Block.Header.Nonce = candidateRequest.Nonce;
        context.TransactionHashes = candidateRequest.TransactionHashes;
        context.Transactions = new Dictionary<UInt256, Transaction>();
        context.VerificationContext = new TransactionVerificationContext();
        context.PreparationPayloads = verifiedPreparations;

        byte[] hashData = context.EnsureHeader().GetSignData(neoSystem.Settings.Network);
        for (int i = 0; i < context.CommitPayloads.Length; i++)
        {
            if (context.GetMessage(context.CommitPayloads[i])?.ViewNumber != context.ViewNumber) continue;
            if (!Crypto.VerifySignature(hashData, context.GetMessage<Commit>(context.CommitPayloads[i]).Signature.Span, context.Validators[i]))
                context.CommitPayloads[i] = null;
        }

        ProcessPrepareRequestTransactions();
        return true;
    }

    private void ReconcilePreProposalPayloads(ExtensiblePayload prepareRequest)
    {
        for (int i = 0; i < context.PreparationPayloads.Length; i++)
        {
            if (i == context.Block.PrimaryIndex || context.PreparationPayloads[i] == null) continue;
            if (!context.GetMessage<PrepareResponse>(context.PreparationPayloads[i]).PreparationHash.Equals(prepareRequest.Hash))
                context.PreparationPayloads[i] = null;
        }

        context.PreparationPayloads[context.Block.PrimaryIndex] = prepareRequest;
        byte[] hashData = context.EnsureHeader().GetSignData(neoSystem.Settings.Network);
        for (int i = 0; i < context.CommitPayloads.Length; i++)
        {
            if (context.GetMessage(context.CommitPayloads[i])?.ViewNumber != context.ViewNumber) continue;
            if (!Crypto.VerifySignature(hashData, context.GetMessage<Commit>(context.CommitPayloads[i]).Signature.Span, context.Validators[i]))
                context.CommitPayloads[i] = null;
        }
    }

    private void OnPrepareResponseReceived(ExtensiblePayload payload, PrepareResponse message)
    {
        if (message.ValidatorIndex == context.Block.PrimaryIndex) return;
        if (message.ViewNumber != context.ViewNumber) return;
        if (context.IsPrimary && !context.RequestSentOrReceived)
        {
            // We are the Primary and have not proposed yet: the PrepareRequest hash (random nonce) cannot be known
            // by any honest backup, so this PrepareResponse is necessarily invalid and must not be cached.
            // TODO: broadcast a consensus message reporting message.ValidatorIndex as potentially malicious.
            DBFTPlugin.PluginLogger?.Warning("Rejected PrepareResponse before PrepareRequest was sent: height={BlockIndex} view={ViewNumber} index={ValidatorIndex}",
                message.BlockIndex, message.ViewNumber, message.ValidatorIndex);
            return;
        }
        if (context.PreparationPayloads[message.ValidatorIndex] != null || context.NotAcceptingPayloadsDueToViewChanging) return;
        if (context.PreparationPayloads[context.Block.PrimaryIndex] != null
            && !message.PreparationHash.Equals(context.PreparationPayloads[context.Block.PrimaryIndex].Hash))
        {
            return;
        }

        // Timeout extension: prepare response has been received with success
        // around 2*15/M=30.0/5 ~ 40% block time (for M=5)
        ExtendTimerByFactor(2);

        DBFTPlugin.PluginLogger?.Information("OnPrepareResponseReceived: height={BlockIndex} view={ViewNumber} index={ValidatorIndex}",
            message.BlockIndex, message.ViewNumber, message.ValidatorIndex);
        context.PreparationPayloads[message.ValidatorIndex] = payload;
        if (context.WatchOnly || context.CommitSent) return;
        if (context.RequestSentOrReceived)
            CheckPreparations();
    }

    private void OnChangeViewReceived(ExtensiblePayload payload, ChangeView message)
    {
        if (message.NewViewNumber <= context.ViewNumber)
            OnRecoveryRequestReceived(payload, message);

        if (context.CommitSent) return;

        var expectedView = context.GetMessage<ChangeView>(context.ChangeViewPayloads[message.ValidatorIndex])?.NewViewNumber ?? 0;
        if (message.NewViewNumber <= expectedView)
            return;

        DBFTPlugin.PluginLogger?.Information("OnChangeViewReceived: height={BlockIndex} view={ViewNumber} index={ValidatorIndex} nv={NewViewNumber} reason={Reason}",
            message.BlockIndex, message.ViewNumber, message.ValidatorIndex, message.NewViewNumber, message.Reason);
        context.ChangeViewPayloads[message.ValidatorIndex] = payload;
        switch (message.Reason)
        {
            case ChangeViewReason.TxRejectedByPolicy:
            case ChangeViewReason.TxInvalid:
                foreach (UInt256 hash in message.RejectedHashes)
                {
                    ECPoint pubkey = context.Validators[message.ValidatorIndex];
                    if (context.InvalidTransactions.TryGet(hash, out var hashset))
                        hashset.Value.Add(pubkey);
                    else
                        context.InvalidTransactions.Add(new ConsensusContext.InvalidTxCacheItem(hash, new HashSet<ECPoint> { pubkey }));
                }
                break;
        }
        CheckExpectedView(message.NewViewNumber);
    }

    private void OnCommitReceived(ExtensiblePayload payload, Commit commit)
    {
        ref ExtensiblePayload existingCommitPayload = ref context.CommitPayloads[commit.ValidatorIndex];
        if (existingCommitPayload != null)
        {
            if (existingCommitPayload.Hash != payload.Hash)
                DBFTPlugin.PluginLogger?.Warning("Rejected Commit: height={BlockIndex} index={ValidatorIndex} view={ViewNumber} existingView={ExistingView}",
                    commit.BlockIndex, commit.ValidatorIndex, commit.ViewNumber, context.GetMessage(existingCommitPayload).ViewNumber);
            return;
        }

        if (commit.ViewNumber == context.ViewNumber)
        {
            if (context.IsPrimary && !context.RequestSentOrReceived)
            {
                // We are the Primary and have not proposed yet: no honest validator can have signed a header
                // for this view, so this Commit is necessarily invalid and must not be cached.
                // TODO: broadcast a consensus message reporting commit.ValidatorIndex as potentially malicious.
                DBFTPlugin.PluginLogger?.Warning("Rejected Commit before PrepareRequest was sent: height={BlockIndex} view={ViewNumber} index={ValidatorIndex}",
                    commit.BlockIndex, commit.ViewNumber, commit.ValidatorIndex);
                return;
            }

            byte[] hashData = context.EnsureHeader()?.GetSignData(neoSystem.Settings.Network);
            if (hashData != null && !Crypto.VerifySignature(hashData, commit.Signature.Span, context.Validators[commit.ValidatorIndex]))
                return;

            existingCommitPayload = payload;
            // Timeout extension: commit has been received with success
            // around 4*15s/M=60.0s/5=12.0s ~ 80% block time (for M=5)
            ExtendTimerByFactor(4);

            DBFTPlugin.PluginLogger?.Information("OnCommitReceived: height={BlockIndex} view={ViewNumber} index={ValidatorIndex} committed={CountCommitted} failed={CountFailed}",
                commit.BlockIndex, commit.ViewNumber, commit.ValidatorIndex, context.CountCommitted, context.CountFailed);

            if (hashData != null)
                CheckCommits();
            return;
        }
        else
        {
            // Receiving commit from another view
            existingCommitPayload = payload;
        }
    }

    private void OnRecoveryMessageReceived(RecoveryMessage message)
    {
        // isRecovering is always set to false again after OnRecoveryMessageReceived
        isRecovering = true;
        int validChangeViews = 0, totalChangeViews = 0, validPrepReq = 0, totalPrepReq = 0;
        int validPrepResponses = 0, totalPrepResponses = 0, validCommits = 0, totalCommits = 0;

        DBFTPlugin.PluginLogger?.Information("OnRecoveryMessageReceived: height={BlockIndex} view={ViewNumber} index={ValidatorIndex}",
            message.BlockIndex, message.ViewNumber, message.ValidatorIndex);
        try
        {
            if (message.ViewNumber > context.ViewNumber)
            {
                if (context.CommitSent) return;
                ExtensiblePayload[] changeViewPayloads = message.GetChangeViewPayloads(context);
                totalChangeViews = changeViewPayloads.Length;
                foreach (ExtensiblePayload changeViewPayload in changeViewPayloads)
                    if (ReverifyAndProcessPayload(changeViewPayload)) validChangeViews++;
            }
            if (message.ViewNumber == context.ViewNumber && !context.NotAcceptingPayloadsDueToViewChanging && !context.CommitSent)
            {
                if (context.RequestSentOrReceived
                    && TrySwitchToQuorumPrepareRequestFromRecovery(message, out int switchValidResponses, out int switchTotalResponses))
                {
                    totalPrepReq = 1;
                    validPrepReq = 1;
                    totalPrepResponses = switchTotalResponses;
                    validPrepResponses = switchValidResponses;
                }
                else
                {
                    if (!context.RequestSentOrReceived)
                    {
                        ExtensiblePayload prepareRequestPayload = message.GetPrepareRequestPayload(context);
                        if (prepareRequestPayload != null)
                        {
                            totalPrepReq = 1;
                            if (ReverifyAndProcessPayload(prepareRequestPayload)) validPrepReq++;
                        }
                    }
                    ExtensiblePayload[] prepareResponsePayloads = message.GetPrepareResponsePayloads(context);
                    totalPrepResponses = prepareResponsePayloads.Length;
                    foreach (ExtensiblePayload prepareResponsePayload in prepareResponsePayloads)
                        if (ReverifyAndProcessPayload(prepareResponsePayload)) validPrepResponses++;
                }
            }
            if (message.ViewNumber <= context.ViewNumber)
            {
                // Ensure we know about all commits from lower view numbers.
                ExtensiblePayload[] commitPayloads = message.GetCommitPayloadsFromRecoveryMessage(context);
                totalCommits = commitPayloads.Length;
                foreach (ExtensiblePayload commitPayload in commitPayloads)
                    if (ReverifyAndProcessPayload(commitPayload)) validCommits++;
            }
        }
        finally
        {
            DBFTPlugin.PluginLogger?.Information("Recovery finished: (valid/total) ChangeViews: {ValidChangeViews}/{TotalChangeViews} " +
                "PrepRequests: {ValidPrepReq}/{TotalPrepReq} PrepResponses: {ValidPrepResponses}/{TotalPrepResponses} Commits: {ValidCommits}/{TotalCommits}",
                validChangeViews, totalChangeViews, validPrepReq, totalPrepReq, validPrepResponses, totalPrepResponses, validCommits, totalCommits);
            isRecovering = false;
        }
    }

    private void OnRecoveryRequestReceived(ExtensiblePayload payload, ConsensusMessage message)
    {
        // We keep track of the payload hashes received in this block, and don't respond with recovery
        // in response to the same payload that we already responded to previously.
        // ChangeView messages include a Timestamp when the change view is sent, thus if a node restarts
        // and issues a change view for the same view, it will have a different hash and will correctly respond
        // again; however replay attacks of the ChangeView message from arbitrary nodes will not trigger an
        // additional recovery message response.
        if (!knownHashes.Add(payload.Hash)) return;

        DBFTPlugin.PluginLogger?.Information("OnRecoveryRequestReceived: height={BlockIndex} index={ValidatorIndex} view={ViewNumber}",
            message.BlockIndex, message.ValidatorIndex, message.ViewNumber);
        if (context.WatchOnly) return;
        if (!context.CommitSent)
        {
            bool shouldSendRecovery = false;
            int allowedRecoveryNodeCount = context.F + 1;
            // Limit recoveries to be sent from an upper limit of `f + 1` nodes
            for (int i = 1; i <= allowedRecoveryNodeCount; i++)
            {
                var chosenIndex = (message.ValidatorIndex + i) % context.Validators.Length;
                if (chosenIndex != context.MyIndex) continue;
                shouldSendRecovery = true;
                break;
            }

            if (!shouldSendRecovery) return;
        }
        var recovery = context.MakeRecoveryMessage();
        if (recovery is not null)
            localNode.Tell(new LocalNode.SendDirectly(recovery));
    }
}
