// Copyright (C) 2015-2026 The Neo Project.
//
// UT_RpcErrorHandling.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Microsoft.AspNetCore.Http;
using Neo.Extensions;
using Neo.Json;
using Neo.Persistence.Providers;
using Neo.SmartContract;
using Neo.SmartContract.Native;
using Neo.Wallets;
using Neo.Wallets.NEP6;
using System.Reflection;
using System.Text;

namespace Neo.Plugins.RpcServer.Tests;

[TestClass]
public class UT_RpcErrorHandling
{
    private MemoryStore _memoryStore;
    private TestMemoryStoreProvider _memoryStoreProvider;
    private NeoSystem _neoSystem;
    private RpcServer _rpcServer;
    private NEP6Wallet _wallet;
    private WalletAccount _walletAccount;

    [TestMethod]
    public async Task InvalidHandlerParametersUseInvalidParamsCode()
    {
        foreach (var (method, parameters) in new (string, JArray)[]
        {
            ("getunclaimedgas", new JArray()),
            ("getcontractstate", new JArray { "zz" }),
            ("getstorage", new JArray { "GasToken", "!" })
        })
        {
            var response = await _rpcServer.ProcessRequestAsync(new DefaultHttpContext(), new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = method,
                ["params"] = parameters
            });
            Assert.AreEqual(RpcError.InvalidParams.Code, response!["error"]!["code"]!.AsNumber());
        }
    }

    [TestMethod]
    [DataRow("faultingmethod")]
    [DataRow("formatfailure")]
    [DataRow("argumentfailure")]
    [DataRow("indexfailure")]
    [DataRow("streamfailure")]
    [DataRow("asyncformatfailure")]
    public async Task UnexpectedHandlerExceptionUsesInternalErrorCode(string method)
    {
        _rpcServer.RegisterMethods(new FaultingHandler());
        var response = await _rpcServer.ProcessRequestAsync(new DefaultHttpContext(), new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = new JArray()
        });
        Assert.AreEqual(RpcError.InternalServerError.Code, response!["error"]!["code"]!.AsNumber());
    }

    [TestMethod]
    public async Task BlockingHandlerPreservesRpcExceptionCode()
    {
        _rpcServer.RegisterMethods(new FaultingHandler());
        var response = await _rpcServer.ProcessRequestAsync(new DefaultHttpContext(), new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "blockingrpcfailure",
            ["params"] = new JArray()
        });

        Assert.AreEqual(RpcError.InvalidRequest.Code, response!["error"]!["code"]!.AsNumber());
        // The exception stored in the faulted task has never been thrown, so it has no stack trace.
        Assert.IsNull(response["error"]!["data"]);
    }

    [TestMethod]
    [DataRow("rpcfailure", "")]
    [DataRow("rpcfailurewithdata", "Details")]
    public async Task RpcExceptionPreservesErrorData(string method, string details)
    {
        _rpcServer.RegisterMethods(new FaultingHandler());
        var response = await _rpcServer.ProcessRequestAsync(new DefaultHttpContext(), new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = new JArray()
        });
        Assert.AreEqual(RpcError.InvalidRequest.Code, response!["error"]!["code"]!.AsNumber());
#if DEBUG
        Assert.IsNotNull(response["error"]!["data"]);
        var data = response["error"]!["data"]!.AsString();
        Assert.IsFalse(data.StartsWith('\n'));
        if (details.Length > 0) Assert.StartsWith(details + "\n", data);
#else
        Assert.AreEqual(details, response["error"]!["data"]?.AsString() ?? string.Empty);
#endif
    }

    private sealed class FaultingHandler
    {
        [RpcMethod]
        public JToken FaultingMethod() => throw new InvalidOperationException("Unexpected failure");

        [RpcMethod]
        public JToken FormatFailure() => throw new FormatException("Invalid stored data");

        [RpcMethod]
        public JToken ArgumentFailure() => throw new ArgumentException("Internal argument error");

        [RpcMethod]
        public JToken IndexFailure() => throw new IndexOutOfRangeException();

        [RpcMethod]
        public JToken StreamFailure() => throw new EndOfStreamException();

        [RpcMethod]
        public Task<JToken> AsyncFormatFailure() => Task.FromException<JToken>(new FormatException("Invalid stored data"));

        [RpcMethod]
        public JToken RpcFailure() => throw new RpcException(RpcError.InvalidRequest);

        [RpcMethod]
        public JToken RpcFailureWithData() => throw new RpcException(RpcError.InvalidRequest.WithData("Details"));

        [RpcMethod]
        public JToken BlockingRpcFailure() => Task.FromException<JToken>(new RpcException(RpcError.InvalidRequest)).Result;
    }

    [TestInitialize]
    public void TestSetup()
    {
        _memoryStore = new MemoryStore();
        _memoryStoreProvider = new TestMemoryStoreProvider(_memoryStore);
        _neoSystem = new NeoSystem(TestProtocolSettings.SoleNode, _memoryStoreProvider);
        _rpcServer = new RpcServer(_neoSystem, RpcServersSettings.Default);
        _wallet = TestUtils.GenerateTestWallet("test-wallet.json");
        _walletAccount = _wallet.CreateAccount();

        // Add some GAS to the wallet account for transactions
        var key = new KeyBuilder(NativeContract.GAS.Id, 20).Add(_walletAccount.ScriptHash);
        var snapshot = _neoSystem.GetSnapshotCache();
        var entry = snapshot.GetAndChange(key, () => new StorageItem(new AccountState()));
        entry.GetInteroperable<AccountState>().Balance = 100_000_000 * NativeContract.GAS.Factor;
        snapshot.Commit();
    }

    [TestMethod]
    public void TestDuplicateTransactionErrorCode()
    {
        // Create a valid transaction
        var snapshot = _neoSystem.GetSnapshotCache();
        var tx = TestUtils.CreateValidTx(snapshot, _wallet, _walletAccount);
        var txString = Convert.ToBase64String(tx.ToArray());

        // Add the transaction to the blockchain to simulate it being already confirmed
        TestUtils.AddTransactionToBlockchain(snapshot, tx);
        snapshot.Commit();

        // Try to send the same transaction again - this should throw an RpcException
        var exception = Assert.ThrowsExactly<RpcException>(() => _rpcServer.SendRawTransaction(txString),
            "Should throw RpcException for transaction already in blockchain");

        // Verify that the error code is -501 (Inventory already exists)
        Assert.AreEqual(RpcError.AlreadyExists.Code, exception.HResult);

        // Also verify that the error object has the correct code
        var error = exception.GetError();
        Assert.AreEqual(RpcError.AlreadyExists.Code, error.Code);
        Assert.AreEqual(RpcError.AlreadyExists.Message, error.Message);
    }

    [TestMethod]
    public async Task TestDuplicateTransactionErrorCodeInJsonResponse()
    {
        // Create a valid transaction
        var snapshot = _neoSystem.GetSnapshotCache();
        var tx = TestUtils.CreateValidTx(snapshot, _wallet, _walletAccount);
        var txString = Convert.ToBase64String(tx.ToArray());

        // Add the transaction to the blockchain to simulate it being already confirmed
        TestUtils.AddTransactionToBlockchain(snapshot, tx);
        snapshot.Commit();

        // Create a JSON-RPC request to send the same transaction again
        var requestBody = $"{{\"jsonrpc\": \"2.0\", \"id\": 1, \"method\": \"sendrawtransaction\", \"params\": [\"{txString}\"]}}";
        var response = await SimulatePostRequest(requestBody);

        // Verify that the error code in the JSON response is -501 (Inventory already exists)
        Assert.IsNotNull(response["error"]);
        Console.WriteLine($"Response: {response}");
        Console.WriteLine($"Error code: {response["error"]["code"].AsNumber()}");
        Console.WriteLine($"Expected code: {RpcError.AlreadyExists.Code}");
        Assert.AreEqual(RpcError.AlreadyExists.Code, response["error"]["code"].AsNumber());

        // The message might include additional data and stack trace in DEBUG mode,
        // so just check that it contains the expected message
        var actualMessage = response["error"]["message"].AsString();
        Assert.Contains(RpcError.AlreadyExists.Message, actualMessage,
            $"Expected message to contain '{RpcError.AlreadyExists.Message}' but got '{actualMessage}'");
    }

    [TestMethod]
    public async Task TestDuplicateTransactionErrorCodeWithDynamicInvoke()
    {
        // Create a valid transaction
        var snapshot = _neoSystem.GetSnapshotCache();
        var tx = TestUtils.CreateValidTx(snapshot, _wallet, _walletAccount);
        var txString = Convert.ToBase64String(tx.ToArray());

        // Add the transaction to the blockchain to simulate it being already confirmed
        TestUtils.AddTransactionToBlockchain(snapshot, tx);
        snapshot.Commit();

        // Create a context and request object to simulate a real RPC call
        var context = new DefaultHttpContext();
        var request = new JObject()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "sendrawtransaction",
            ["params"] = new JArray { txString },
        };

        // Process the request directly through the RPC server
        var response = await _rpcServer.ProcessRequestAsync(context, request);

        // Verify that the error code in the JSON response is -501 (Inventory already exists)
        Assert.IsNotNull(response["error"]);
        Console.WriteLine($"Response: {response}");
        Console.WriteLine($"Error code: {response["error"]["code"].AsNumber()}");
        Console.WriteLine($"Expected code: {RpcError.AlreadyExists.Code}");
        Assert.AreEqual(RpcError.AlreadyExists.Code, response["error"]["code"].AsNumber());

        // The message might include additional data and stack trace in DEBUG mode,
        // so just check that it contains the expected message
        var actualMessage = response["error"]["message"].AsString();
        Assert.Contains(RpcError.AlreadyExists.Message, actualMessage,
            $"Expected message to contain '{RpcError.AlreadyExists.Message}' but got '{actualMessage}'");
    }

    [TestMethod]
    public void TestTargetInvocationExceptionUnwrapping()
    {
        // Create a valid transaction
        var snapshot = _neoSystem.GetSnapshotCache();
        var tx = TestUtils.CreateValidTx(snapshot, _wallet, _walletAccount);
        var txString = Convert.ToBase64String(tx.ToArray());

        // Add the transaction to the blockchain to simulate it being already confirmed
        TestUtils.AddTransactionToBlockchain(snapshot, tx);
        snapshot.Commit();

        // Get the SendRawTransaction method via reflection
        var sendRawTransactionMethod = typeof(RpcServer).GetMethod("SendRawTransaction",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
        Assert.IsNotNull(sendRawTransactionMethod, "SendRawTransaction method should exist");

        try
        {
            // This will throw a TargetInvocationException wrapping an RpcException
            sendRawTransactionMethod.Invoke(_rpcServer, [txString]);
            Assert.Fail("Expected TargetInvocationException");
        }
        catch (TargetInvocationException ex)
        {
            // Verify that the inner exception is an RpcException with the correct error code
            Assert.IsInstanceOfType<RpcException>(ex.InnerException);
            var rpcEx = (RpcException)ex.InnerException;
            Assert.AreEqual(RpcError.AlreadyExists.Code, rpcEx.HResult);

            // Verify that the error object has the correct code
            var error = rpcEx.GetError();
            Assert.AreEqual(RpcError.AlreadyExists.Code, error.Code);
            Assert.AreEqual(RpcError.AlreadyExists.Message, error.Message);

            var unwrappedException = RpcServer.UnwrapException(ex);
            Assert.IsInstanceOfType<RpcException>(unwrappedException);
            Assert.AreEqual(RpcError.AlreadyExists.Code, unwrappedException.HResult);
        }
    }

    [TestMethod]
    public void TestDynamicInvokeDelegateExceptionUnwrapping()
    {
        // Create a delegate that throws an RpcException
        Func<string> testDelegate = () =>
        {
            // Throw an RpcException with a specific error code
            throw new RpcException(RpcError.InvalidRequest);
        };

        try
        {
            // Use DynamicInvoke to call the delegate, which will wrap the exception
            testDelegate.DynamicInvoke();
            Assert.Fail("Expected TargetInvocationException");
        }
        catch (TargetInvocationException ex)
        {
            // Verify that the inner exception is an RpcException with the correct error code
            Assert.IsInstanceOfType<RpcException>(ex.InnerException);
            var rpcEx = (RpcException)ex.InnerException;
            Assert.AreEqual(RpcError.InvalidRequest.Code, rpcEx.HResult);

            // Verify that the error object has the correct code
            var error = rpcEx.GetError();
            Assert.AreEqual(RpcError.InvalidRequest.Code, error.Code);
            Assert.AreEqual(RpcError.InvalidRequest.Message, error.Message);

            var unwrappedException = RpcServer.UnwrapException(ex);

            // Verify that the unwrapped exception is the original RpcException
            Assert.IsInstanceOfType<RpcException>(unwrappedException);
            Assert.AreEqual(RpcError.InvalidRequest.Code, unwrappedException.HResult);

            // Verify it's the same instance as the inner exception
            Assert.AreSame(ex.InnerException, unwrappedException);
        }
    }

    [TestMethod]
    public void TestAggregateExceptionUnwrapping()
    {
        // Create an RpcException to be wrapped
        var innerException = new RpcException(RpcError.InvalidRequest);

        // Create an AggregateException that wraps the RpcException
        var aggregateException = new AggregateException("Aggregate exception for testing", innerException);

        var unwrappedException = RpcServer.UnwrapException(aggregateException);

        // Verify that the unwrapped exception is the original RpcException
        Assert.IsInstanceOfType<RpcException>(unwrappedException);
        Assert.AreEqual(RpcError.InvalidRequest.Code, unwrappedException.HResult);

        // Verify it's the same instance as the inner exception
        Assert.AreSame(innerException, unwrappedException);

        // Also test with multiple inner exceptions
        var multiException = new AggregateException("Multiple exceptions",
            new RpcException(RpcError.InvalidRequest),
            new ArgumentException("Test argument exception"));

        // With multiple inner exceptions, the AggregateException should not be unwrapped
        var multiUnwrapped = RpcServer.UnwrapException(multiException);
        Assert.AreSame(multiException, multiUnwrapped);
    }

    [TestMethod]
    public void TestUnwrapExceptionWithNestedWrappers()
    {
        var original = new RpcException(RpcError.InvalidRequest);
        var wrapped = new TargetInvocationException(
            new AggregateException(
                new TargetInvocationException(
                    new AggregateException(original))));

        Assert.AreSame(original, RpcServer.UnwrapException(wrapped));

        var multiple = new AggregateException(original, new InvalidOperationException());
        Assert.AreSame(multiple, RpcServer.UnwrapException(new TargetInvocationException(multiple)));
    }

    [TestMethod]
    public async Task TestDynamicInvokeExceptionUnwrapping()
    {
        // Create a valid transaction
        var snapshot = _neoSystem.GetSnapshotCache();
        var tx = TestUtils.CreateValidTx(snapshot, _wallet, _walletAccount);
        var txString = Convert.ToBase64String(tx.ToArray());

        // Add the transaction to the blockchain to simulate it being already confirmed
        TestUtils.AddTransactionToBlockchain(snapshot, tx);
        snapshot.Commit();

        // Create a context and request object to simulate a real RPC call
        var context = new DefaultHttpContext();
        var request = new JObject()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "sendrawtransaction",
            ["params"] = new JArray { txString },
        };

        // Process the request - this should use the standard RPC processing
        var response = await _rpcServer.ProcessRequestAsync(context, request);

        // Verify that the error code in the JSON response is -501 (Inventory already exists)
        Assert.IsNotNull(response["error"]);
        Console.WriteLine($"Response: {response}");
        Console.WriteLine($"Error code: {response["error"]["code"].AsNumber()}");
        Console.WriteLine($"Expected code: {RpcError.AlreadyExists.Code}");
        Assert.AreEqual(RpcError.AlreadyExists.Code, response["error"]["code"].AsNumber());

        // The message might include additional data and stack trace in DEBUG mode,
        // so just check that it contains the expected message
        var actualMessage = response["error"]["message"].AsString();
        Assert.Contains(RpcError.AlreadyExists.Message, actualMessage,
            $"Expected message to contain '{RpcError.AlreadyExists.Message}' but got '{actualMessage}'");
    }

    // Helper to simulate processing a raw POST request
    private async Task<JToken> SimulatePostRequest(string requestBody)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(requestBody));
        context.Request.ContentType = "application/json";

        JToken requestJson = null;
        JToken responseJson = null;
        try
        {
            requestJson = JToken.Parse(requestBody);
        }
        catch (FormatException)
        {
            // Simulate ProcessAsync behavior for malformed JSON
            return new JObject() { ["error"] = RpcError.BadRequest.ToJson() };
        }

        if (requestJson is JObject singleRequest)
        {
            try
            {
                // Extract the method and parameters
                var method = singleRequest["method"].AsString();
                var parameters = singleRequest["params"] as JArray;

                // For sendrawtransaction, directly call the method to ensure proper error handling
                if (method == "sendrawtransaction" && parameters != null && parameters.Count > 0)
                {
                    try
                    {
                        var result = _rpcServer.SendRawTransaction(parameters[0].AsString());
                        // Create a successful response
                        responseJson = new JObject()
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = singleRequest["id"],
                            ["result"] = result,
                        };
                    }
                    catch (RpcException ex)
                    {
                        // Create an error response with the correct error code
                        responseJson = new JObject()
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = singleRequest["id"],
                            ["error"] = ex.GetError().ToJson(),
                        };
                    }
                }
                else
                {
                    // For other methods, use the standard processing
                    responseJson = await _rpcServer.ProcessRequestAsync(context, singleRequest);
                }
            }
            catch (Exception)
            {
                // Fallback to standard processing
                responseJson = await _rpcServer.ProcessRequestAsync(context, singleRequest);
            }
        }
        else if (requestJson is JArray batchRequest)
        {
            if (batchRequest.Count == 0)
            {
                // Simulate ProcessAsync behavior for empty batch
                responseJson = new JObject()
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = RpcError.InvalidRequest.ToJson(),
                };
            }
            else
            {
                // Process each request in the batch
                var tasks = batchRequest.Cast<JObject>().Select(p => _rpcServer.ProcessRequestAsync(context, p));
                var results = await Task.WhenAll(tasks);
                responseJson = new JArray(results.Where(p => p != null));
            }
        }
        else
        {
            // Should not happen with valid JSON
            responseJson = new JObject() { ["error"] = RpcError.InvalidRequest.ToJson() };
        }

        return responseJson;
    }
}
