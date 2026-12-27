// Copyright (C) 2015-2026 The Neo Project.
//
// UT_ConsensusService.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Akka.Actor;
using Akka.TestKit;
using Akka.TestKit.MsTest;
using Microsoft.Extensions.Configuration;
using Neo.Cryptography.ECC;
using Neo.Extensions;
using Neo.Ledger;
using Neo.Network.P2P;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Persistence.Providers;
using Neo.Plugins.DBFTPlugin.Consensus;
using Neo.Plugins.DBFTPlugin.Messages;
using Neo.Plugins.DBFTPlugin.Types;
using Neo.Sign;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.VM;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Neo.Plugins.DBFTPlugin.Tests;

[TestClass]
public class UT_ConsensusService : TestKit
{
    private NeoSystem neoSystem;
    private TestProbe localNode;
    private TestProbe taskManager;
    private TestProbe blockchain;
    private TestProbe txRouter;
    private MockWallet testWallet;
    private MemoryStore memoryStore;

    [TestInitialize]
    public void Setup()
    {
        // Create test probes for actor dependencies
        localNode = CreateTestProbe("localNode");
        taskManager = CreateTestProbe("taskManager");
        blockchain = CreateTestProbe("blockchain");
        txRouter = CreateTestProbe("txRouter");

        // Create memory store
        memoryStore = new MemoryStore();
        var storeProvider = new MockMemoryStoreProvider(memoryStore);

        // Create NeoSystem with correct constructor
        neoSystem = new NeoSystem(MockProtocolSettings.Default, storeProvider);

        // Setup test wallet
        testWallet = new MockWallet(MockProtocolSettings.Default);
        testWallet.AddAccount(MockProtocolSettings.Default.StandbyValidators[0]);
    }

    [TestCleanup]
    public void Cleanup()
    {
        neoSystem?.Dispose();
        Shutdown();
    }

    private ExtensiblePayload CreateConsensusPayload(ConsensusMessage message)
    {
        return new ExtensiblePayload
        {
            Category = "dBFT",
            ValidBlockStart = 0,
            ValidBlockEnd = 100,
            Sender = Contract.GetBFTAddress(MockProtocolSettings.Default.StandbyValidators),
            Data = message.ToArray(),
            Witness = new Witness
            {
                InvocationScript = ReadOnlyMemory<byte>.Empty,
                VerificationScript = new[] { (byte)OpCode.PUSH1 }
            }
        };
    }

    [TestMethod]
    public void InvalidTransactionsRetainExistingEntriesAfterFullChangeView()
    {
        using var context = new ConsensusContext(neoSystem, MockBlockchain.CreateDefaultSettings(), testWallet);
        var originalHash = UInt256.Zero;
        context.InvalidTransactions.Add(new ConsensusContext.InvalidTxCacheItem(originalHash, new HashSet<ECPoint>()));
        int count = neoSystem.Settings.MemoryPoolMaxTransactions + ushort.MaxValue;
        for (int i = 1; i < count; i++)
        {
            var bytes = new byte[32];
            BitConverter.GetBytes(i).CopyTo(bytes, 0);
            context.InvalidTransactions.Add(new ConsensusContext.InvalidTxCacheItem(new UInt256(bytes), new HashSet<ECPoint>()));
        }
        Assert.AreEqual(count, context.InvalidTransactions.Count);
        Assert.IsTrue(context.InvalidTransactions.TryGet(originalHash, out _));
    }

    [TestMethod]
    public void InvalidTransactionsSurviveViewChangesAndNewBlocks()
    {
        using var context = new ConsensusContext(neoSystem, MockBlockchain.CreateDefaultSettings(), testWallet);
        context.Reset(0);
        context.InvalidTransactions.Add(new ConsensusContext.InvalidTxCacheItem(UInt256.Zero,
            context.Validators.Take(context.F + 1).ToHashSet()));
        context.Reset(1);
        Assert.IsTrue(context.InvalidTransactions.TryGet(UInt256.Zero, out var rejected));
        Assert.IsTrue(rejected.Value.Count > context.F);
        context.Reset(0);
        Assert.IsTrue(context.InvalidTransactions.TryGet(UInt256.Zero, out _));
        context.Reset(0);
        Assert.IsTrue(context.InvalidTransactions.TryGet(UInt256.Zero, out _));
    }

    [TestMethod]
    public void TestConsensusServiceCreation()
    {
        // Arrange
        var settings = MockBlockchain.CreateDefaultSettings();

        // Act
        var consensusService = Sys.ActorOf(ConsensusService.Props(neoSystem, settings, testWallet));

        // Assert
        Assert.IsNotNull(consensusService);

        // Verify the service is responsive and doesn't crash on unknown messages
        consensusService.Tell("unknown_message");
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None);

        // Verify the actor is still alive
        Watch(consensusService);
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None); // Should not receive Terminated message
    }

    [TestMethod]
    public void TestConsensusServiceStart()
    {
        // Arrange
        var settings = MockBlockchain.CreateDefaultSettings();
        var consensusService = Sys.ActorOf(ConsensusService.Props(neoSystem, settings, testWallet));

        // Act
        consensusService.Tell(new ConsensusService.Start());

        // Assert - The service should start without throwing exceptions
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None);
    }

    [TestMethod]
    public void TestConsensusServiceReceivesBlockchainMessages()
    {
        // Arrange
        var settings = MockBlockchain.CreateDefaultSettings();
        var consensusService = Sys.ActorOf(ConsensusService.Props(neoSystem, settings, testWallet));

        // Start the consensus service
        consensusService.Tell(new ConsensusService.Start());

        // Create a test block
        var block = new Block
        {
            Header = new Header
            {
                Index = 1,
                PrimaryIndex = 0,
                Timestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Nonce = 0,
                NextConsensus = Contract.GetBFTAddress(MockProtocolSettings.Default.StandbyValidators),
                PrevHash = UInt256.Zero,
                MerkleRoot = UInt256.Zero,
                Witness = new Witness
                {
                    InvocationScript = ReadOnlyMemory<byte>.Empty,
                    VerificationScript = new[] { (byte)OpCode.PUSH1 }
                }
            },
            Transactions = Array.Empty<Transaction>()
        };

        // Act
        consensusService.Tell(new Blockchain.PersistCompleted(block));

        // Assert - The service should handle the message without throwing
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None);
    }

    [TestMethod]
    public void TestConsensusServiceHandlesExtensiblePayload()
    {
        // Arrange
        var settings = MockBlockchain.CreateDefaultSettings();
        var consensusService = Sys.ActorOf(ConsensusService.Props(neoSystem, settings, testWallet));

        // Start the consensus service
        consensusService.Tell(new ConsensusService.Start());

        // Create a test extensible payload
        var payload = new ExtensiblePayload
        {
            Category = "dBFT",
            ValidBlockStart = 0,
            ValidBlockEnd = 100,
            Sender = Contract.GetBFTAddress(MockProtocolSettings.Default.StandbyValidators),
            Data = new byte[] { 0x01, 0x02, 0x03 },
            Witness = new Witness
            {
                InvocationScript = ReadOnlyMemory<byte>.Empty,
                VerificationScript = new[] { (byte)OpCode.PUSH1 }
            }
        };

        // Act
        consensusService.Tell(payload);

        // Assert - The service should handle the payload without throwing
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None);
    }

    [TestMethod]
    public void TestConsensusServiceHandlesValidConsensusMessage()
    {
        // Arrange
        var settings = MockBlockchain.CreateDefaultSettings();
        var consensusService = Sys.ActorOf(ConsensusService.Props(neoSystem, settings, testWallet));
        consensusService.Tell(new ConsensusService.Start());

        // Create a valid PrepareRequest message
        var prepareRequest = new PrepareRequest
        {
            Version = 0,
            PrevHash = UInt256.Zero,
            ViewNumber = 0,
            Timestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Nonce = 0,
            TransactionHashes = Array.Empty<UInt256>()
        };

        var payload = CreateConsensusPayload(prepareRequest);

        // Act
        consensusService.Tell(payload);

        // Assert - Service should process the message without crashing
        ExpectNoMsg(TimeSpan.FromMilliseconds(200), cancellationToken: CancellationToken.None);

        // Verify the actor is still responsive
        Watch(consensusService);
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None); // Should not receive Terminated message
    }

    [TestMethod]
    public void TestConsensusServiceRejectsInvalidPayload()
    {
        // Arrange
        var settings = MockBlockchain.CreateDefaultSettings();
        var consensusService = Sys.ActorOf(ConsensusService.Props(neoSystem, settings, testWallet));
        consensusService.Tell(new ConsensusService.Start());

        // Create an invalid payload (wrong category)
        var invalidPayload = new ExtensiblePayload
        {
            Category = "InvalidCategory",
            ValidBlockStart = 0,
            ValidBlockEnd = 100,
            Sender = Contract.GetBFTAddress(MockProtocolSettings.Default.StandbyValidators),
            Data = new byte[] { 0x01, 0x02, 0x03 },
            Witness = new Witness
            {
                InvocationScript = ReadOnlyMemory<byte>.Empty,
                VerificationScript = new[] { (byte)OpCode.PUSH1 }
            }
        };

        // Act
        consensusService.Tell(invalidPayload);

        // Assert - Service should ignore invalid payload and remain stable
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None);

        // Verify the actor is still alive and responsive
        Watch(consensusService);
        ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None);
    }

    [TestMethod]
    public void TestConsensusServiceRejectsNonCanonicalValidityRanges()
    {
        var settings = MockBlockchain.CreateDefaultSettings();
        var consensusServiceRef = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, testWallet));
        var actor = consensusServiceRef.UnderlyingActor;
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        var context = GetConsensusContext(actor);
        var blockIndex = context.Block.Index;
        var primaryIndex = context.Block.PrimaryIndex;
        var prepareRequest = new PrepareRequest
        {
            BlockIndex = blockIndex,
            ValidatorIndex = primaryIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = Math.Max(context.PrevHeader.Timestamp + 1, TimeProvider.Current.UtcNow.ToTimestampMS()),
            TransactionHashes = Array.Empty<UInt256>()
        };
        var canonical = context.CreatePayload(prepareRequest);

        ExtensiblePayload WithRange(uint start, uint end) => new()
        {
            Category = canonical.Category,
            ValidBlockStart = start,
            ValidBlockEnd = end,
            Sender = canonical.Sender,
            Data = canonical.Data,
            Witness = canonical.Witness
        };

        foreach (var invalid in new[]
        {
            WithRange(1, blockIndex + 1),
            WithRange(0, blockIndex + 1)
        })
        {
            InvokeConsensusMethod(actor, "OnConsensusPayload", invalid);
            Assert.IsFalse(context.RequestSentOrReceived);
            Assert.IsNull(context.PreparationPayloads[primaryIndex]);
        }

        InvokeConsensusMethod(actor, "OnConsensusPayload", canonical);
        Assert.AreSame(canonical, context.PreparationPayloads[primaryIndex]);
    }

    [TestMethod]
    public void TestConsensusServiceRejectsUnauthenticatedHeadersBeforeCaching()
    {
        var settings = MockBlockchain.CreateDefaultSettings();
        var serviceRef = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, testWallet));
        var actor = serviceRef.UnderlyingActor;
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        var context = GetConsensusContext(actor);
        byte validatorIndex = context.Block.PrimaryIndex;

        ExtensiblePayload CreatePayload(RecoveryRequest message, UInt160 sender) => new()
        {
            Category = "dBFT",
            ValidBlockStart = 0,
            ValidBlockEnd = message.BlockIndex,
            Sender = sender,
            Data = message.ToArray(),
            Witness = new Witness()
        };

        var futureMessage = new RecoveryRequest
        {
            BlockIndex = context.Block.Index + 1,
            ValidatorIndex = validatorIndex,
            ViewNumber = context.ViewNumber
        };
        var futurePayload = CreatePayload(futureMessage, context.GetSender(validatorIndex));
        var currentMessage = new RecoveryRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = validatorIndex,
            ViewNumber = context.ViewNumber
        };
        byte otherValidatorIndex = (byte)((validatorIndex + 1) % context.Validators.Length);
        var mismatchedSenderPayload = CreatePayload(currentMessage, context.GetSender(otherValidatorIndex));

        InvokeConsensusMethod(actor, "OnConsensusPayload", futurePayload);
        InvokeConsensusMethod(actor, "OnConsensusPayload", mismatchedSenderPayload);

        var cache = GetMessageCache(context);
        Assert.IsFalse(cache.TryGetValue(futurePayload, out _));
        Assert.IsFalse(cache.TryGetValue(mismatchedSenderPayload, out _));
        Assert.AreEqual(0, GetKnownHashes(actor).Count);
    }

    [TestMethod]
    public void ConsensusMessageCacheRotatesOnViewChange()
    {
        using var context = new ConsensusContext(neoSystem, MockBlockchain.CreateDefaultSettings(), testWallet);
        context.Reset(0);
        var payload = context.CreatePayload(new RecoveryRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = context.Block.PrimaryIndex,
            ViewNumber = context.ViewNumber
        });
        var originalCache = GetMessageCache(context);
        Assert.IsTrue(originalCache.TryGetValue(payload, out _));

        context.Reset(1);

        var rotatedCache = GetMessageCache(context);
        Assert.AreNotSame(originalCache, rotatedCache);
        Assert.IsFalse(rotatedCache.TryGetValue(payload, out _));
    }

    [TestMethod]
    public void TestConsensusServiceRoutesConsensusMessagesIntoContextState()
    {
        var settings = MockBlockchain.CreateDefaultSettings();
        var consensusServiceRef = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, testWallet));
        var actor = consensusServiceRef.UnderlyingActor;

        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        var context = GetConsensusContext(actor);
        var blockIndex = context.Block.Index;
        var viewNumber = context.ViewNumber;
        var primaryIndex = context.Block.PrimaryIndex;
        var validTimestamp = Math.Max(context.PrevHeader.Timestamp + 1, TimeProvider.Current.UtcNow.ToTimestampMS());
        var prepareRequest = new PrepareRequest
        {
            BlockIndex = blockIndex,
            ValidatorIndex = primaryIndex,
            ViewNumber = viewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = validTimestamp,
            Nonce = 7,
            TransactionHashes = Array.Empty<UInt256>()
        };
        var prepareRequestPayload = context.CreatePayload(prepareRequest);

        InvokeConsensusMethod(actor, "OnConsensusPayload", prepareRequestPayload);

        Assert.AreSame(prepareRequestPayload, context.PreparationPayloads[primaryIndex]);
        Assert.IsTrue(context.RequestSentOrReceived);
        Assert.AreEqual(validTimestamp, context.Block.Timestamp);
        Assert.IsEmpty(context.TransactionHashes);

        var responseValidatorIndex = primaryIndex == 0 ? 1 : 0;
        var prepareResponse = new PrepareResponse
        {
            BlockIndex = blockIndex,
            ValidatorIndex = (byte)responseValidatorIndex,
            ViewNumber = viewNumber,
            PreparationHash = prepareRequestPayload.Hash
        };
        var prepareResponsePayload = context.CreatePayload(prepareResponse);

        InvokeConsensusMethod(actor, "OnConsensusPayload", prepareResponsePayload);

        Assert.AreSame(prepareResponsePayload, context.PreparationPayloads[responseValidatorIndex]);

        var rejectedHash = UInt256.Parse("0x1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef");
        var changeView = new ChangeView
        {
            BlockIndex = blockIndex,
            ValidatorIndex = 2,
            ViewNumber = viewNumber,
            Timestamp = validTimestamp + 1,
            Reason = ChangeViewReason.TxInvalid,
            RejectedHashes = [rejectedHash]
        };
        var changeViewPayload = context.CreatePayload(changeView);

        InvokeConsensusMethod(actor, "OnConsensusPayload", changeViewPayload);

        Assert.AreSame(changeViewPayload, context.ChangeViewPayloads[2]);
        CollectionAssert.Contains(context.InvalidTransactions[rejectedHash].Value.ToArray(), context.Validators[2]);

        context.TransactionHashes = null;
        var commit = new Commit
        {
            BlockIndex = blockIndex,
            ValidatorIndex = 3,
            ViewNumber = viewNumber,
            Signature = new byte[64]
        };
        var commitPayload = context.CreatePayload(commit);

        InvokeConsensusMethod(actor, "OnConsensusPayload", commitPayload);

        Assert.AreSame(commitPayload, context.CommitPayloads[3]);

        var recoveryRequest = new RecoveryRequest
        {
            BlockIndex = blockIndex,
            ValidatorIndex = 0,
            ViewNumber = viewNumber,
            Timestamp = validTimestamp + 2
        };
        var recoveryRequestPayload = context.CreatePayload(recoveryRequest);

        var originalMyIndex = context.MyIndex;
        context.MyIndex = -1;
        InvokeConsensusMethod(actor, "OnConsensusPayload", recoveryRequestPayload);
        context.MyIndex = originalMyIndex;

        CollectionAssert.Contains(GetKnownHashes(actor).ToArray(), recoveryRequestPayload.Hash);

        var recoveryMessage = new RecoveryMessage
        {
            BlockIndex = blockIndex,
            ValidatorIndex = 4,
            ViewNumber = viewNumber,
            ChangeViewMessages = new Dictionary<byte, RecoveryMessage.ChangeViewPayloadCompact>(),
            PreparationMessages = new Dictionary<byte, RecoveryMessage.PreparationPayloadCompact>(),
            CommitMessages = new Dictionary<byte, RecoveryMessage.CommitPayloadCompact>()
        };
        var recoveryMessagePayload = context.CreatePayload(recoveryMessage);

        InvokeConsensusMethod(actor, "OnConsensusPayload", recoveryMessagePayload);

        Assert.IsFalse(GetBooleanField(actor, "isRecovering"));
    }

    [TestMethod]
    public void TestConsensusServiceExecutesSendAndCheckPaths()
    {
        var settings = CreateCompatibleSettings();

        var primaryServiceRef = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, new TestSigner()));
        var primaryActor = primaryServiceRef.UnderlyingActor;

        InvokeConsensusMethod(primaryActor, "OnStart");
        Assert.IsTrue(GetBooleanField(primaryActor, "started"));

        var primaryContext = GetConsensusContext(primaryActor);
        primaryContext.MyIndex = primaryContext.Block.PrimaryIndex;

        InvokeConsensusMethod(primaryActor, "SendPrepareRequest");

        var prepareRequestPayload = primaryContext.PreparationPayloads[primaryContext.MyIndex];
        Assert.IsNotNull(prepareRequestPayload);
        Assert.IsNotNull(primaryContext.TransactionHashes);

        InvokeConsensusMethod(primaryActor, "RequestChangeView", ChangeViewReason.Timeout, null);

        Assert.IsNotNull(primaryContext.ChangeViewPayloads[primaryContext.MyIndex]);

        var backupServiceRef = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, new TestSigner()));
        var backupActor = backupServiceRef.UnderlyingActor;

        InvokeConsensusMethod(backupActor, "InitializeConsensus", (byte)0);

        var backupContext = GetConsensusContext(backupActor);
        backupContext.TransactionHashes = Array.Empty<UInt256>();
        backupContext.Transactions = new Dictionary<UInt256, Transaction>();
        backupContext.PreparationPayloads[backupContext.Block.PrimaryIndex] = prepareRequestPayload;

        Assert.IsTrue((bool)InvokeConsensusMethod(backupActor, "CheckPrepareResponse"));
        Assert.IsNotNull(backupContext.PreparationPayloads[backupContext.MyIndex]);

        var extraPreparationValidators = Enumerable.Range(0, backupContext.Validators.Length)
            .Where(index => index != backupContext.Block.PrimaryIndex && index != backupContext.MyIndex)
            .Take(backupContext.M - 2);
        foreach (var validatorIndex in extraPreparationValidators)
        {
            backupContext.PreparationPayloads[validatorIndex] = WithWitness(backupContext.CreatePayload(new PrepareResponse
            {
                BlockIndex = backupContext.Block.Index,
                ValidatorIndex = (byte)validatorIndex,
                ViewNumber = backupContext.ViewNumber,
                PreparationHash = prepareRequestPayload.Hash
            }));
        }

        InvokeConsensusMethod(backupActor, "CheckPreparations");

        Assert.IsNotNull(backupContext.CommitPayloads[backupContext.MyIndex]);

        var extraCommitValidators = Enumerable.Range(0, backupContext.Validators.Length)
            .Where(index => index != backupContext.MyIndex)
            .Take(backupContext.M - 1);
        foreach (var validatorIndex in extraCommitValidators)
        {
            backupContext.CommitPayloads[validatorIndex] = WithWitness(backupContext.CreatePayload(new Commit
            {
                BlockIndex = backupContext.Block.Index,
                ValidatorIndex = (byte)validatorIndex,
                ViewNumber = backupContext.ViewNumber,
                Signature = new byte[64]
            }));
        }

        InvokeConsensusMethod(backupActor, "CheckCommits");

        Assert.IsTrue(backupContext.BlockSent);
    }

    [TestMethod]
    public void TestViewTimeoutRemainsPositiveAtHighViews()
    {
        var settings = CreateCompatibleSettings();
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, new TestSigner()));
        var actor = service.UnderlyingActor;
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        var context = GetConsensusContext(actor);

        foreach (byte view in new byte[] { 15, 16, 27, 30, 254 })
        {
            context.Reset(view);
            InvokeConsensusMethod(actor, "RequestChangeView", ChangeViewReason.Timeout, null);
            var expected = TimeSpan.FromMilliseconds(context.TimePerBlock.TotalMilliseconds * (1L << Math.Min(view + 2, 20)));
            Assert.AreEqual(expected, GetExpectedDelay(actor), $"view {view}");
        }
    }

    [TestMethod]
    public void TestViewTimeoutRetainsNormalBackoff()
    {
        var settings = CreateCompatibleSettings();
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, new TestSigner()));
        var actor = service.UnderlyingActor;
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        var context = GetConsensusContext(actor);

        InvokeConsensusMethod(actor, "RequestChangeView", ChangeViewReason.Timeout, null);
        Assert.AreEqual(TimeSpan.FromMinutes(1), GetExpectedDelay(actor));

        context.Reset(4);
        InvokeConsensusMethod(actor, "RequestChangeView", ChangeViewReason.Timeout, null);
        Assert.AreEqual(TimeSpan.FromMinutes(16), GetExpectedDelay(actor));
    }

    [TestMethod]
    public void TestMaximumViewDoesNotWrapOrSendChangeView()
    {
        var settings = CreateCompatibleSettings();
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, new TestSigner()));
        var actor = service.UnderlyingActor;
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        var context = GetConsensusContext(actor);
        context.Reset(byte.MaxValue);

        InvokeConsensusMethod(actor, "RequestChangeView", ChangeViewReason.Timeout, null);

        Assert.AreEqual(byte.MaxValue, context.ViewNumber);
        Assert.AreEqual(TimeSpan.FromMilliseconds(context.TimePerBlock.TotalMilliseconds * (1L << 20)), GetExpectedDelay(actor));
        Assert.IsNull(context.ChangeViewPayloads[context.MyIndex]);
        var invalidChangeView = new ChangeView { ViewNumber = byte.MaxValue, ValidatorIndex = 0 };
        Assert.AreEqual(byte.MaxValue, invalidChangeView.NewViewNumber);
        Assert.IsFalse(invalidChangeView.Verify(MockProtocolSettings.Default));
    }

    [TestMethod]
    public void TestCommitResendTimeoutDoesNotOverflowWithLongBlockInterval()
    {
        var settings = CreateCompatibleSettings();
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, new TestSigner()));
        var actor = service.UnderlyingActor;
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        var context = GetConsensusContext(actor);
        context.MyIndex = (context.Block.PrimaryIndex + 1) % context.Validators.Length;
        context.TimePerBlock = TimeSpan.FromMinutes(30);
        context.CommitPayloads[context.MyIndex] = WithWitness(context.CreatePayload(new Commit
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = (byte)context.MyIndex,
            ViewNumber = context.ViewNumber,
            Signature = new byte[64]
        }));

        InvokeConsensusMethod(actor, "OnTimer", CreateTimer(context.Block.Index, context.ViewNumber));

        Assert.AreEqual(TimeSpan.FromHours(1), GetExpectedDelay(actor));
    }

    [TestMethod]
    public void TestConsensusServiceExecutesWarningAndLifecyclePaths()
    {
        var settings = CreateCompatibleSettings();
        var serviceRef = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, settings, new TestSigner()));
        var actor = serviceRef.UnderlyingActor;

        InvokeConsensusMethod(actor, "OnStart");
        Assert.IsTrue(GetBooleanField(actor, "started"));

        var context = GetConsensusContext(actor);
        Assert.IsNotNull(context.Validators);
        context.ChangeViewPayloads ??= new ExtensiblePayload[context.Validators.Length];
        context.LastChangeViewPayloads ??= new ExtensiblePayload[context.Validators.Length];

        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)1);
        Assert.AreEqual(1, context.ViewNumber);

        var invalidPayload = WithWitness(new ExtensiblePayload
        {
            Category = "dBFT",
            ValidBlockStart = 0,
            ValidBlockEnd = context.Block.Index,
            Sender = context.GetSender(context.MyIndex),
            Data = new byte[] { 0xff },
            Witness = new Witness
            {
                InvocationScript = ReadOnlyMemory<byte>.Empty,
                VerificationScript = new byte[] { (byte)OpCode.PUSH1 }
            }
        });

        InvokeConsensusMethod(actor, "OnConsensusPayload", invalidPayload);

        // PrepareRequest with timestamp from future.
        var futurePrepareRequest = WithWitness(context.CreatePayload(new PrepareRequest
        {
            BlockIndex = context.Block.Index + 1,
            ValidatorIndex = (byte)context.MyIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = Math.Max(context.PrevHeader.Timestamp + 1, TimeProvider.Current.UtcNow.ToTimestampMS()),
            Nonce = 1,
            TransactionHashes = Array.Empty<UInt256>()
        }));

        InvokeConsensusMethod(actor, "OnConsensusPayload", futurePrepareRequest);

        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);

        context = GetConsensusContext(actor);

        var invalidTimestampRequest = WithWitness(context.CreatePayload(new PrepareRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = context.Block.PrimaryIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = context.PrevHeader.Timestamp,
            Nonce = 2,
            TransactionHashes = Array.Empty<UInt256>()
        }));

        InvokeConsensusMethod(actor, "OnConsensusPayload", invalidTimestampRequest);

        Assert.IsNull(context.PreparationPayloads[context.Block.PrimaryIndex]);
        Assert.IsTrue(context.ViewChanging);
        Assert.IsNotNull(context.ChangeViewPayloads[context.MyIndex]);

        // PrepareRequest carrying transaction that is already on-chain.
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        Assert.IsFalse(context.ViewChanging);

        var tx1 = new Transaction
        {
            Script = new byte[] { (byte)OpCode.PUSH1 },
            Attributes = [],
            Signers = [new Signer { Account = UInt160.Zero, Scopes = WitnessScope.None }],
            Witnesses = [Witness.Empty],
            ValidUntilBlock = context.Block.Index + 1
        };
        const byte prefixTransaction = 11;
        var height = context.Block.Index - 1;
        context.Snapshot.Add(new KeyBuilder(NativeContract.Ledger.Id, prefixTransaction).Add(tx1.Hash),
            new StorageItem(new TransactionState { BlockIndex = height, Transaction = tx1 }));
        Assert.IsTrue(NativeContract.Ledger.ContainsTransaction(context.Snapshot, tx1.Hash));

        context = GetConsensusContext(actor);
        var duplicatingTxRequest = WithWitness(context.CreatePayload(new PrepareRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = context.Block.PrimaryIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = context.PrevHeader.Timestamp,
            Nonce = 2,
            TransactionHashes = [tx1.Hash]
        }));

        InvokeConsensusMethod(actor, "OnConsensusPayload", duplicatingTxRequest);

        Assert.IsNull(context.PreparationPayloads[context.Block.PrimaryIndex]);
        Assert.IsTrue(context.ViewChanging);
        Assert.IsNotNull(context.ChangeViewPayloads[context.MyIndex]);

        // PrepareRequest carrying transaction that has on-chain Conflicts record.
        InvokeConsensusMethod(actor, "InitializeConsensus", (byte)0);
        Assert.IsFalse(context.ViewChanging);

        var tx2 = new Transaction
        {
            Script = new byte[] { (byte)OpCode.PUSH1 },
            Attributes = [new Conflicts() { Hash = tx1.Hash }],
            Signers = [new Signer { Account = UInt160.Zero, Scopes = WitnessScope.None }],
            Witnesses = [Witness.Empty],
            ValidUntilBlock = context.Block.Index + 2
        };

        context = GetConsensusContext(actor);
        var conflictingTxRequest = WithWitness(context.CreatePayload(new PrepareRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = context.Block.PrimaryIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = context.PrevHeader.Timestamp,
            Nonce = 2,
            TransactionHashes = [tx2.Hash]
        }));

        InvokeConsensusMethod(actor, "OnConsensusPayload", duplicatingTxRequest);

        Assert.IsNull(context.PreparationPayloads[context.Block.PrimaryIndex]);
        Assert.IsTrue(context.ViewChanging);
        Assert.IsNotNull(context.ChangeViewPayloads[context.MyIndex]);

        var existingCommit = WithWitness(context.CreatePayload(new Commit
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = 2,
            ViewNumber = context.ViewNumber,
            Signature = new byte[64]
        }));
        context.CommitPayloads[2] = existingCommit;

        var conflictingCommit = WithWitness(context.CreatePayload(new Commit
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = 2,
            ViewNumber = context.ViewNumber,
            Signature = Enumerable.Repeat((byte)1, 64).ToArray()
        }));

        InvokeConsensusMethod(actor, "OnConsensusPayload", conflictingCommit);

        Assert.AreSame(existingCommit, context.CommitPayloads[2]);

        context.TransactionHashes = Array.Empty<UInt256>();
        context.Transactions = new Dictionary<UInt256, Transaction>();

        var validPrepareRequest = WithWitness(context.CreatePayload(new PrepareRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = context.Block.PrimaryIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = Math.Max(context.PrevHeader.Timestamp + 1, TimeProvider.Current.UtcNow.ToTimestampMS()),
            Nonce = 3,
            TransactionHashes = Array.Empty<UInt256>()
        }));
        context.PreparationPayloads[context.Block.PrimaryIndex] = validPrepareRequest;
        context.CommitPayloads[context.MyIndex] = WithWitness(context.CreatePayload(new Commit
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = (byte)context.MyIndex,
            ViewNumber = context.ViewNumber,
            Signature = new byte[64]
        }));

        var recoveryRequest = WithWitness(context.CreatePayload(new RecoveryRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = (byte)(context.Validators.Length - 1),
            ViewNumber = context.ViewNumber,
            Timestamp = TimeProvider.Current.UtcNow.ToTimestampMS()
        }));

        InvokeConsensusMethod(actor, "OnConsensusPayload", recoveryRequest);

        CollectionAssert.Contains(GetKnownHashes(actor).ToArray(), recoveryRequest.Hash);

        InvokeConsensusMethod(actor, "OnTimer", CreateTimer(context.Block.Index, context.ViewNumber));

        GetKnownHashes(actor).Add(UInt256.Zero);

        InvokeConsensusMethod(actor, "OnPersistCompleted", CreatePersistedBlock(context));

        Assert.IsEmpty(GetKnownHashes(actor));

        InvokeConsensusMethod(actor, "PostStop");
        Assert.IsFalse(GetBooleanField(actor, "started"));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void RecoveryMessage_RejectsEmptyCompactInvocation(int kind)
    {
        var message = new RecoveryMessage
        {
            BlockIndex = 1,
            ValidatorIndex = 0,
            ViewNumber = kind == 0 ? (byte)1 : (byte)0,
            ChangeViewMessages = [],
            PreparationMessages = [],
            CommitMessages = []
        };
        if (kind == 0)
            message.ChangeViewMessages[0] = new RecoveryMessage.ChangeViewPayloadCompact
            { ValidatorIndex = 0, OriginalViewNumber = 0, Timestamp = 1, InvocationScript = ReadOnlyMemory<byte>.Empty };
        else if (kind == 1)
            message.PreparationMessages[0] = new RecoveryMessage.PreparationPayloadCompact
            { ValidatorIndex = 0, InvocationScript = ReadOnlyMemory<byte>.Empty };
        else
            message.CommitMessages[0] = new RecoveryMessage.CommitPayloadCompact
            { ValidatorIndex = 0, ViewNumber = 0, Signature = new byte[64], InvocationScript = ReadOnlyMemory<byte>.Empty };

        Assert.ThrowsExactly<FormatException>(() => ConsensusMessage.DeserializeFrom(message.ToArray()));

        // Non-empty scripts pass structural checks; signature checks remain in reverification.
        var script = new byte[] { (byte)OpCode.PUSH1 };
        if (kind == 0) message.ChangeViewMessages[0].InvocationScript = script;
        else if (kind == 1) message.PreparationMessages[0].InvocationScript = script;
        else message.CommitMessages[0].InvocationScript = script;
        var decoded = (RecoveryMessage)ConsensusMessage.DeserializeFrom(message.ToArray());
        Assert.IsTrue(decoded.Verify(neoSystem.Settings));
    }

    [TestMethod]
    public void RecoveryReverification_MissingReplyTimesOut()
    {
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, CreateCompatibleSettings(), new TestSigner()));
        var actor = service.UnderlyingActor;
        typeof(ConsensusService).GetField("blockchain", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(actor, blockchain.Ref);
        var payload = new ExtensiblePayload { Category = "dBFT", Sender = UInt160.Zero, Witness = new Witness() };
        Assert.IsFalse((bool)InvokeConsensusMethod(actor, "ReverifyAndProcessPayload", payload));
        blockchain.ExpectMsg<Blockchain.Reverify>(cancellationToken: CancellationToken.None);
        Assert.AreSame(actor, service.UnderlyingActor);
    }

    [TestMethod]
    public void RecoveryReverification_NullWitnessDoesNotReachBlockchain()
    {
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, CreateCompatibleSettings(), new TestSigner()));
        var actor = service.UnderlyingActor;
        typeof(ConsensusService).GetField("blockchain", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(actor, blockchain.Ref);
        Assert.IsFalse((bool)InvokeConsensusMethod(actor, "ReverifyAndProcessPayload", new ExtensiblePayload { Category = "dBFT", Sender = UInt160.Zero, Witness = null }));
        blockchain.ExpectNoMsg(TimeSpan.FromMilliseconds(100), cancellationToken: CancellationToken.None);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void PrepareResponseBeforeRequest_OnlyAcceptsBackup(bool fromPrimary)
    {
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, CreateCompatibleSettings(), new TestSigner()));
        var actor = service.UnderlyingActor;
        InvokeConsensusMethod(actor, "OnStart");
        var context = GetConsensusContext(actor);
        Assert.IsTrue(context.IsBackup);
        Assert.IsFalse(context.RequestSentOrReceived);
        Assert.IsNull(context.Transactions);

        var request = WithWitness(context.CreatePayload(new PrepareRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = context.Block.PrimaryIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = Math.Max(context.PrevHeader.Timestamp + 1, TimeProvider.Current.UtcNow.ToTimestampMS()),
            Nonce = 123,
            TransactionHashes = new[] { UInt256.Zero }
        }));
        var index = fromPrimary ? context.Block.PrimaryIndex : (byte)((context.Block.PrimaryIndex + 1) % context.Validators.Length);
        var response = WithWitness(context.CreatePayload(new PrepareResponse
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = index,
            ViewNumber = context.ViewNumber,
            PreparationHash = request.Hash
        }));
        service.Tell(new Blockchain.RelayResult(response, VerifyResult.Succeed));
        Assert.IsNull(context.PreparationPayloads[context.Block.PrimaryIndex]);
        if (!fromPrimary) Assert.AreSame(response, context.PreparationPayloads[index]);
        Assert.IsFalse(context.RequestSentOrReceived);

        // A relayed transaction must not crash or restart the waiting backup.
        service.Tell(new Transaction { Signers = [], Attributes = [], Witnesses = [], Script = new byte[] { (byte)OpCode.RET } });
        Assert.AreSame(actor, service.UnderlyingActor);
        Assert.IsTrue(GetBooleanField(actor, "started"));

        // A subsequent legitimate request must still initialize proposal state.
        service.Tell(new Blockchain.RelayResult(request, VerifyResult.Succeed));
        Assert.AreSame(request, context.PreparationPayloads[context.Block.PrimaryIndex]);
        Assert.IsTrue(context.RequestSentOrReceived);
        Assert.IsNotNull(context.Transactions);
        CollectionAssert.AreEqual(new[] { UInt256.Zero }, context.TransactionHashes);
    }

    [TestMethod]
    public void InvalidCommit_DoesNotExtendTimer()
    {
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, CreateCompatibleSettings(), new TestSigner()));
        var actor = service.UnderlyingActor;
        InvokeConsensusMethod(actor, "OnStart");
        var context = GetConsensusContext(actor);
        Assert.IsTrue(context.IsBackup);

        var request = WithWitness(context.CreatePayload(new PrepareRequest
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = context.Block.PrimaryIndex,
            ViewNumber = context.ViewNumber,
            Version = context.Block.Version,
            PrevHash = context.Block.PrevHash,
            Timestamp = Math.Max(context.PrevHeader.Timestamp + 1, TimeProvider.Current.UtcNow.ToTimestampMS()),
            Nonce = 123,
            TransactionHashes = []
        }));
        service.Tell(new Blockchain.RelayResult(request, VerifyResult.Succeed));
        Assert.IsNotNull(context.EnsureHeader());
        Assert.IsFalse(context.CommitSent);

        var delayField = typeof(ConsensusService).GetField("expected_delay", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var delayBefore = (TimeSpan)delayField.GetValue(actor)!;
        for (byte attempt = 1; attempt <= 3; attempt++)
        {
            var signature = new byte[64];
            signature[0] = attempt;
            var commit = WithWitness(context.CreatePayload(new Commit
            {
                BlockIndex = context.Block.Index,
                ValidatorIndex = context.Block.PrimaryIndex,
                ViewNumber = context.ViewNumber,
                Signature = signature
            }));
            service.Tell(new Blockchain.RelayResult(commit, VerifyResult.Succeed));
            Assert.IsNull(context.CommitPayloads[context.Block.PrimaryIndex]);
        }

        Assert.AreEqual(delayBefore, (TimeSpan)delayField.GetValue(actor)!);
    }

    [TestMethod]
    public void Primary_RejectsPrepareResponseAndCommitBeforePrepareRequest()
    {
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(neoSystem, CreateCompatibleSettings(), new TestSigner()));
        var actor = service.UnderlyingActor;
        InvokeConsensusMethod(actor, "OnStart");
        var context = GetConsensusContext(actor);
        context.MyIndex = context.Block.PrimaryIndex;
        Assert.IsTrue(context.IsPrimary);
        Assert.IsFalse(context.RequestSentOrReceived);

        var byzIndex = (byte)((context.Block.PrimaryIndex + 1) % context.Validators.Length);
        var bogusResponse = WithWitness(context.CreatePayload(new PrepareResponse
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = byzIndex,
            ViewNumber = context.ViewNumber,
            PreparationHash = UInt256.Zero
        }));
        var bogusCommit = WithWitness(context.CreatePayload(new Commit
        {
            BlockIndex = context.Block.Index,
            ValidatorIndex = byzIndex,
            ViewNumber = context.ViewNumber,
            Signature = new byte[64]
        }));
        service.Tell(new Blockchain.RelayResult(bogusResponse, VerifyResult.Succeed));
        service.Tell(new Blockchain.RelayResult(bogusCommit, VerifyResult.Succeed));
        Assert.IsNull(context.PreparationPayloads[byzIndex]);
        Assert.IsNull(context.CommitPayloads[byzIndex]);

        InvokeConsensusMethod(actor, "SendPrepareRequest");

        Assert.IsTrue(context.RequestSentOrReceived);
        Assert.IsNull(context.PreparationPayloads[byzIndex]);
        Assert.IsNull(context.CommitPayloads[byzIndex]);
        Assert.AreEqual(1, context.PreparationPayloads.Count(p => p != null));
    }

    [TestMethod]
    [DataRow(7)]
    [DataRow(1)]
    public void Primary_KeepsProposalAfterRestart(int validatorsCount)
    {
        var protocol = ProtocolSettings.Default with
        {
            Network = MockProtocolSettings.Default.Network,
            StandbyCommittee = MockProtocolSettings.Default.StandbyCommittee,
            ValidatorsCount = validatorsCount
        };
        var storeProvider = new MockMemoryStoreProvider(new MemoryStore());
        using var system = new NeoSystem(protocol, storeProvider);
        var tx = CreateValidatorsTransaction(protocol);
        system.Blockchain.Ask<Blockchain.FillCompleted>(new Blockchain.FillMemoryPool([tx]), CancellationToken.None).GetAwaiter().GetResult();
        Assert.AreEqual(1, system.MemPool.Count);
        var primaryKey = NativeContract.NEO.GetNextBlockValidators(system.StoreView, validatorsCount)[1 % validatorsCount];

        // The primary sends its PrepareRequest and stops before its Commit.
        var service = StartValidator(system, new ValidatorSigner(primaryKey, signsBlocks: false));
        var proposal = localNode.FishForMessage<LocalNode.SendDirectly>(
            p => ConsensusMessage.DeserializeFrom(((ExtensiblePayload)p.Inventory).Data) is PrepareRequest,
            cancellationToken: CancellationToken.None).Inventory;
        Watch(service);
        Sys.Stop(service);
        ExpectTerminated(service, cancellationToken: CancellationToken.None);

        // It starts again on the same store with an empty memory pool.
        using var restartedSystem = new NeoSystem(protocol, storeProvider);
        Assert.AreEqual(0, restartedSystem.MemPool.Count);
        service = StartValidator(restartedSystem, new ValidatorSigner(primaryKey, signsBlocks: true));
        var context = GetConsensusContext(service.UnderlyingActor);
        Assert.IsTrue(context.IsPrimary);
        Assert.IsTrue(context.RequestSentOrReceived);
        Assert.AreEqual(proposal.Hash, context.PreparationPayloads[context.MyIndex].Hash);
        CollectionAssert.AreEqual(new[] { tx.Hash }, context.TransactionHashes);
        Assert.IsTrue(context.Transactions.ContainsKey(tx.Hash));
        var resent = localNode.FishForMessage<LocalNode.SendDirectly>(
            p => ConsensusMessage.DeserializeFrom(((ExtensiblePayload)p.Inventory).Data) is PrepareRequest,
            cancellationToken: CancellationToken.None).Inventory;
        Assert.AreEqual(proposal.Hash, resent.Hash);

        // The responses to the original proposal are enough for its Commit.
        for (int i = 1; i < context.M; i++)
        {
            Assert.IsFalse(context.CommitSent);
            var response = WithWitness(context.CreatePayload(new PrepareResponse
            {
                BlockIndex = context.Block.Index,
                ValidatorIndex = (byte)((context.MyIndex + i) % validatorsCount),
                ViewNumber = context.ViewNumber,
                PreparationHash = proposal.Hash
            }));
            TellAndWait(service, new Blockchain.RelayResult(response, VerifyResult.Succeed));
        }
        Assert.IsTrue(context.CommitSent);
    }

    private TestActorRef<ConsensusService> StartValidator(NeoSystem system, ISigner signer)
    {
        var service = ActorOfAsTestActorRef<ConsensusService>(ConsensusService.Props(system, CreateCompatibleSettings(), signer));
        typeof(ConsensusService).GetField("localNode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service.UnderlyingActor, localNode.Ref);
        TellAndWait(service, new ConsensusService.Start());
        return service;
    }

    /// <summary>Returns once the actor has processed the message.</summary>
    private static void TellAndWait(IActorRef actor, object message)
    {
        actor.Tell(message);
        actor.Ask<ActorIdentity>(new Identify(null), CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>A transaction paid by the validators, which own the initial GAS. The signatures are placeholders.</summary>
    private static Transaction CreateValidatorsTransaction(ProtocolSettings protocol)
    {
        var validators = protocol.StandbyValidators;
        int m = validators.Count - (validators.Count - 1) / 3;
        using ScriptBuilder invocation = new();
        for (int i = 0; i < m; i++)
            invocation.EmitPush(new byte[64]);
        return new Transaction
        {
            NetworkFee = 1_00000000,
            ValidUntilBlock = 100,
            Signers = [new Signer { Account = Contract.GetBFTAddress(validators), Scopes = WitnessScope.None }],
            Attributes = [],
            Script = new byte[] { (byte)OpCode.RET },
            Witnesses =
            [
                new Witness
                {
                    InvocationScript = invocation.ToArray(),
                    VerificationScript = Contract.CreateMultiSigRedeemScript(m, validators)
                }
            ]
        };
    }

    private static ConsensusContext GetConsensusContext(ConsensusService actor)
    {
        return (ConsensusContext)typeof(ConsensusService)
            .GetField("context", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(actor)!;
    }

    private static HashSet<UInt256> GetKnownHashes(ConsensusService actor)
    {
        return (HashSet<UInt256>)typeof(ConsensusService)
            .GetField("knownHashes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(actor)!;
    }

    private static ConditionalWeakTable<ExtensiblePayload, ConsensusMessage> GetMessageCache(ConsensusContext context)
    {
        return (ConditionalWeakTable<ExtensiblePayload, ConsensusMessage>)typeof(ConsensusContext)
            .GetField("cachedMessages", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(context)!;
    }

    private static bool GetBooleanField(ConsensusService actor, string fieldName)
    {
        return (bool)typeof(ConsensusService)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(actor)!;
    }

    private static TimeSpan GetExpectedDelay(ConsensusService actor)
    {
        return (TimeSpan)typeof(ConsensusService)
            .GetField("expected_delay", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(actor)!;
    }

    private static object InvokeConsensusMethod(ConsensusService actor, string methodName, params object[] args)
    {
        return typeof(ConsensusService)
            .GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(actor, args);
    }

    private static ExtensiblePayload WithWitness(ExtensiblePayload payload)
    {
        payload.Witness ??= new Witness
        {
            InvocationScript = new byte[] { (byte)OpCode.PUSH1 },
            VerificationScript = new byte[] { (byte)OpCode.PUSH1 }
        };
        return payload;
    }

    private static object CreateTimer(uint height, byte viewNumber)
    {
        var timerType = typeof(ConsensusService).GetNestedType("Timer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var timer = Activator.CreateInstance(timerType)!;
        timerType.GetField("Height", BindingFlags.Instance | BindingFlags.Public)!.SetValue(timer, height);
        timerType.GetField("ViewNumber", BindingFlags.Instance | BindingFlags.Public)!.SetValue(timer, viewNumber);
        return timer;
    }

    private static Block CreatePersistedBlock(ConsensusContext context)
    {
        return new Block
        {
            Header = new Header
            {
                Index = context.Block.Index,
                PrimaryIndex = context.Block.PrimaryIndex,
                Timestamp = Math.Max(context.PrevHeader.Timestamp + 1, TimeProvider.Current.UtcNow.ToTimestampMS()),
                Nonce = 42,
                NextConsensus = context.Block.NextConsensus,
                PrevHash = context.Block.PrevHash,
                MerkleRoot = UInt256.Zero,
                Witness = new Witness
                {
                    InvocationScript = ReadOnlyMemory<byte>.Empty,
                    VerificationScript = new byte[] { (byte)OpCode.PUSH1 }
                }
            },
            Transactions = Array.Empty<Transaction>()
        };
    }

    private DbftSettings CreateCompatibleSettings()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["ApplicationConfiguration:DBFTPlugin:RecoveryLogs"] = "ConsensusState",
                ["ApplicationConfiguration:DBFTPlugin:IgnoreRecoveryLogs"] = "false",
                ["ApplicationConfiguration:DBFTPlugin:AutoStart"] = "false",
                ["ApplicationConfiguration:DBFTPlugin:Network"] = neoSystem.Settings.Network.ToString(),
                ["ApplicationConfiguration:DBFTPlugin:MaxBlockSize"] = "262144",
                ["ApplicationConfiguration:DBFTPlugin:MaxBlockSystemFee"] = "150000000000"
            })
            .Build();

        return new DbftSettings(config.GetSection("ApplicationConfiguration:DBFTPlugin"));
    }

    private sealed class TestSigner : ISigner
    {
        private static readonly byte[] SignatureBytes = new byte[64];
        private static readonly byte[] InvocationScript = [(byte)OpCode.PUSH1];

        public bool ContainsSignable(ECPoint publicKey) => true;

        public Witness SignExtensiblePayload(ExtensiblePayload payload, DataCache dataCache, uint network)
        {
            return new Witness
            {
                InvocationScript = InvocationScript,
                VerificationScript = InvocationScript
            };
        }

        public ReadOnlyMemory<byte> SignBlock(Block block, ECPoint publicKey, uint network)
        {
            return SignatureBytes;
        }
    }

    /// <summary>Owns one validator key. Its payloads can be saved and loaded again.</summary>
    private sealed class ValidatorSigner(ECPoint validator, bool signsBlocks) : ISigner
    {
        public bool ContainsSignable(ECPoint publicKey) => validator.Equals(publicKey);

        public Witness SignExtensiblePayload(ExtensiblePayload payload, DataCache dataCache, uint network)
        {
            return new Witness
            {
                InvocationScript = new byte[] { (byte)OpCode.PUSH1 },
                VerificationScript = Contract.CreateSignatureRedeemScript(validator)
            };
        }

        public ReadOnlyMemory<byte> SignBlock(Block block, ECPoint publicKey, uint network)
        {
            return signsBlocks ? new byte[64] : throw new InvalidOperationException("Block signing is disabled");
        }
    }
}
