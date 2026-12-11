// Copyright (C) 2015-2026 The Neo Project.
//
// RpcServer.SmartContract.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Json;
using Neo.Network.P2P.Payloads;
using Neo.Persistence;
using Neo.Plugins.RpcServer.Diagnostics;
using Neo.Plugins.RpcServer.Model;
using Neo.SmartContract;
using Neo.SmartContract.Iterators;
using Neo.SmartContract.Native;
using Neo.VM;
using Neo.VM.Types;
using Neo.Wallets;

namespace Neo.Plugins.RpcServer;

partial class RpcServer
{
    private readonly Dictionary<Guid, Session> sessions = new();
    private Timer? timer;

    private void Initialize_SmartContract()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.MaxSessions);
        if (settings.SessionEnabled)
            timer = new(OnTimer, null, settings.SessionExpirationTime, settings.SessionExpirationTime);
    }

    internal void Dispose_SmartContract()
    {
        timer?.Dispose();
        Session[] toBeDestroyed;
        lock (sessions)
        {
            toBeDestroyed = sessions.Values.ToArray();
            sessions.Clear();
        }
        foreach (var session in toBeDestroyed)
            session.Dispose();
    }

    internal void OnTimer(object? state)
    {
        List<Session> toBeDestroyed = new();
        lock (sessions)
        {
            foreach (var session in sessions.Values)
                if (DateTime.UtcNow >= session.StartTime + settings.SessionExpirationTime)
                    toBeDestroyed.Add(session);
            foreach (var session in toBeDestroyed)
                sessions.Remove(session.Id);
        }
        foreach (var session in toBeDestroyed)
            session.Dispose();
    }

    private JObject GetInvokeResult(byte[] script, Signer[]? signers = null, Witness[]? witnesses = null, bool useDiagnostic = false)
    {
        if (useDiagnostic && !settings.AllowDiagnostic)
            throw new RpcException(RpcError.AccessDenied);

        JObject json = new();
        Session session = new(system, script, signers, witnesses, settings.MaxGasInvoke, useDiagnostic ? new Diagnostic() : null);
        try
        {
            json["script"] = Convert.ToBase64String(script);
            json["state"] = session.Engine.State;
            // Gas consumed in the unit of datoshi, 1 GAS = 10^8 datoshi
            json["gasconsumed"] = session.Engine.FeeConsumed.ToString();
            json["exception"] = GetExceptionMessage(session.Engine.FaultException);
            var resultSerializer = new InvokeResultJsonSerializer(session, settings.MaxItemResponseSize,
                settings.MaxResultStackSize, settings.MaxNotificationsSize);
            json["notifications"] = resultSerializer.Notifications(session.Engine.Notifications);
            if (useDiagnostic)
            {
                var diagnostic = (Diagnostic)session.Engine.Diagnostic!;
                json["diagnostics"] = new JObject()
                {
                    ["invokedcontracts"] = ToJson(diagnostic.Root!),
                    ["traces"] = diagnostic.Root!.ToJson(),
                    ["storagechanges"] = ToJson(session.Engine.SnapshotCache.GetChangeSet())
                };
            }
            json["stack"] = resultSerializer.ResultStack(session.Engine.ResultStack);
            if (session.Engine.State != VMState.FAULT)
            {
                ProcessInvokeWithWallet(json, script, signers);
            }
        }
        catch
        {
            session.Dispose();
            throw;
        }
        if (session.Iterators.Count == 0 || !settings.SessionEnabled)
        {
            session.Dispose();
        }
        else
        {
            bool accepted;
            lock (sessions)
            {
                accepted = sessions.Count < settings.MaxSessions;
                if (accepted)
                    sessions.Add(session.Id, session);
            }
            if (!accepted)
            {
                session.Dispose();
                throw new RpcException(RpcError.AccessDenied.WithData("State iterator session capacity reached."));
            }
            json["session"] = session.Id.ToString();
        }
        return json;
    }

    static JObject ToJson(DiagnosticRoot root)
    {
        var json = new JObject() { ["hash"] = root.ScriptHash.ToString() };
        if (root.Calls.Count > 0)
        {
            json["call"] = new JArray(root.Calls.Select(p => ToJson(p, root.ScriptHash)).Where(p => p != null));
        }
        return json;
    }

    static JObject? ToJson(DiagnosticNode node, UInt160 parentHash)
    {
        var (hash, calls) = node switch
        {
            DynamicScriptInfo call => (call.ScriptHash, call.Calls),
            InternalCallInfo call => (parentHash, call.Calls),
            InvocationInfo call => (call.ScriptHash, call.Calls),
            _ => (null, null)
        };
        if (hash is null || calls is null) return null;
        var json = new JObject { ["hash"] = hash.ToString() };
        if (calls.Count > 0)
            json["call"] = new JArray(calls.Select(p => ToJson(p, hash)).Where(p => p != null));
        return json;
    }

    protected static JArray ToJson(IEnumerable<KeyValuePair<StorageKey, DataCache.Trackable>> changes)
    {
        var array = new JArray();
        foreach (var entry in changes)
        {
            array.Add(new JObject
            {
                ["state"] = entry.Value.State.ToString(),
                ["key"] = Convert.ToBase64String(entry.Key.ToArray()),
                ["value"] = Convert.ToBase64String(entry.Value.Item.Value.ToArray())
            });
        }
        return array;
    }

    /// <summary>
    /// Invokes a function on a contract.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "invokefunction",
    ///   "params": [
    ///     "An UInt160 ScriptHash",  // the contract address
    ///     "operation",  // the operation to invoke
    ///     [{"type": "ContractParameterType", "value": "The parameter value"}],  // ContractParameter, the arguments
    ///     [{
    ///       // The part of the Signer
    ///       "account": "An UInt160 or Base58Check address", // The account of the signer, required
    ///       "scopes": "WitnessScope", // WitnessScope, required
    ///       "allowedcontracts": ["The contract hash(UInt160)"], // optional
    ///       "allowedgroups": ["PublicKey"], // ECPoint, i.e. ECC PublicKey, optional
    ///       "rules": [{"action": "WitnessRuleAction", "condition": {/*A json of WitnessCondition*/}}] // WitnessRule
    ///       // The part of the Witness, optional
    ///       "invocation": "A Base64-encoded string",
    ///       "verification": "A Base64-encoded string"
    ///     }], // A JSON array of signers and witnesses, optional
    ///     false // useDiagnostic, a bool value indicating whether to use diagnostic information, optional
    ///   ]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "script": "A Base64-encoded string",
    ///     "state": "A string of VMState",
    ///     "gasconsumed": "An integer number in string",
    ///     "exception": null,
    ///     "stack": [{"type": "The stack item type", "value": "The stack item value"}],
    ///     "notifications": [
    ///       {"eventname": "The event name", "contract": "The contract hash", "state": {"interface": "A string", "id": "The GUID string"}}
    ///     ],
    ///     "diagnostics": {
    ///       "invokedcontracts": {"hash": "The contract hash", "call": [{"hash": "The contract hash"}]},
    ///       "traces": {"type": "root", "calls": []},
    ///       "storagechanges": [
    ///         {
    ///           "state": "The TrackState string",
    ///           "key": "The Base64-encoded key",
    ///           "value": "The Base64-encoded value"
    ///         }
    ///         // ...
    ///       ] // The storage changes
    ///     }, // The diagnostics, optional, if useDiagnostic is true
    ///     "session": "A GUID string"
    ///   }
    /// }</code>
    /// <para>
    /// <c>notifications</c> and <c>stack</c> are always arrays. <c>exception</c>
    /// is always present and is usually <c>null</c>. <c>session</c> is added only
    /// when the result owns an iterator and sessions are enabled. If a wallet is
    /// open, signers are supplied, and execution does not end in <c>FAULT</c>,
    /// the result may also contain either a Base64 <c>tx</c> or a JSON
    /// <c>pendingsignature</c> object.
    /// </para>
    /// </summary>
    /// <param name="scriptHash">The script hash of the contract to invoke.</param>
    /// <param name="operation">The operation to invoke.</param>
    /// <param name="args">The arguments to pass to the function.</param>
    /// <param name="signersAndWitnesses">The signers and witnesses of the transaction.</param>
    /// <param name="useDiagnostic">A boolean value indicating whether to use diagnostic information.</param>
    /// <returns>The result of the function invocation.</returns>
    /// <exception cref="RpcException">
    /// Thrown when the script hash is invalid, the contract is not found, or the verification fails.
    /// </exception>
    [RpcMethod]
    protected internal virtual JToken InvokeFunction(UInt160 scriptHash, string operation,
        ContractParameter[]? args = null, SignersAndWitnesses signersAndWitnesses = default, bool useDiagnostic = false)
    {
        var (signers, witnesses) = signersAndWitnesses;
        byte[] script;
        using (var sb = new ScriptBuilder())
        {
            script = sb.EmitDynamicCall(scriptHash, operation, args ?? []).ToArray();
        }
        return GetInvokeResult(script, signers, witnesses, useDiagnostic);
    }

    /// <summary>
    /// Invokes a script.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "invokescript",
    ///   "params": [
    ///     "A Base64-encoded script", // the script to invoke
    ///     [{
    ///       // The part of the Signer
    ///       "account": "An UInt160 or Base58Check address", // The account of the signer, required
    ///       "scopes": "WitnessScope", // WitnessScope, required
    ///       "allowedcontracts": ["The contract hash(UInt160)"], // optional
    ///       "allowedgroups": ["PublicKey"], // ECPoint, i.e. ECC PublicKey, optional
    ///       "rules": [{"action": "WitnessRuleAction", "condition": {/* A json of WitnessCondition */ }}], // WitnessRule
    ///       // The part of the Witness, optional
    ///       "invocation": "A Base64-encoded string",
    ///       "verification": "A Base64-encoded string"
    ///     }], // A JSON array of signers and witnesses, optional
    ///     false // useDiagnostic, a bool value indicating whether to use diagnostic information, optional
    ///   ]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {
    ///     "script": "A Base64-encoded script",
    ///     "state": "A string of VMState", // see VMState
    ///     "gasconsumed": "An integer number in string", // The gas consumed
    ///     "exception": null,
    ///     "stack": [
    ///       {"type": "The stack item type", "value": "The stack item value"} // A stack item in the stack
    ///       // ...
    ///     ],
    ///     "notifications": [
    ///       {"eventname": "The event name", // The name of the event
    ///        "contract": "The contract hash", // The hash of the contract
    ///        "state": {"interface": "A string", "id": "The GUID string"} // The state of the event
    ///       }
    ///     ],
    ///     "diagnostics": {
    ///       "invokedcontracts": {"hash": "The contract hash", "call": [{"hash": "The contract hash"}]},
    ///       "traces": {"type": "root", "calls": []},
    ///       "storagechanges": [
    ///         {
    ///           "state": "The TrackState string",
    ///           "key": "The Base64-encoded key",
    ///           "value": "The Base64-encoded value"
    ///         }
    ///         // ...
    ///       ] // The storage changes
    ///     }, // The diagnostics, optional, if useDiagnostic is true
    ///     "session": "A GUID string"
    ///   }
    /// }</code>
    /// <para>
    /// <c>notifications</c> and <c>stack</c> are always arrays. <c>exception</c>
    /// is always present and is usually <c>null</c>. <c>session</c> is added only
    /// when the result owns an iterator and sessions are enabled. If a wallet is
    /// open, signers are supplied, and execution does not end in <c>FAULT</c>,
    /// the result may also contain either a Base64 <c>tx</c> or a JSON
    /// <c>pendingsignature</c> object.
    /// </para>
    /// </summary>
    /// <param name="script">The script to invoke.</param>
    /// <param name="signersAndWitnesses">The signers and witnesses of the transaction.</param>
    /// <param name="useDiagnostic">A boolean value indicating whether to use diagnostic information.</param>
    /// <returns>The result of the script invocation.</returns>
    /// <exception cref="RpcException">
    /// Thrown when the script is invalid, the verification fails, or the script hash is invalid.
    /// </exception>
    [RpcMethod]
    protected internal virtual JToken InvokeScript(byte[] script,
        SignersAndWitnesses signersAndWitnesses = default, bool useDiagnostic = false)
    {
        var (signers, witnesses) = signersAndWitnesses;
        return GetInvokeResult(script, signers, witnesses, useDiagnostic);
    }

    /// <summary>
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "traverseiterator",
    ///   "params": [
    ///     "A GUID string(The session id)",
    ///     "A GUID string(The iterator id)",
    ///     100, // An integer number(The number of items to traverse)
    ///   ]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": [{"type": "The stack item type", "value": "The stack item value"}]
    /// }</code>
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="iteratorId">The iterator id.</param>
    /// <param name="count">The number of items to traverse.</param>
    /// <returns>A JSON array containing up to <paramref name="count"/> remaining
    /// iterator items. A negative count returns an empty array.</returns>
    [RpcMethod]
    protected internal virtual JToken TraverseIterator(Guid sessionId, Guid iteratorId, int count)
    {
        settings.SessionEnabled.True_Or(RpcError.SessionsDisabled);

        Result.True_Or(() => count <= settings.MaxIteratorResultItems,
            RpcError.InvalidParams.WithData($"Invalid iterator items count {nameof(count)}"));

        lock (sessions)
        {
            Session session = Result.Ok_Or(() => sessions[sessionId], RpcError.UnknownSession);

            var iterator = Result.Ok_Or(() => session.Iterators[iteratorId], RpcError.UnknownIterator);
            var json = new JArray();
            while (count-- > 0 && iterator.Next())
                json.Add(iterator.Value(out _).ToJson());
            return json;
        }
    }

    /// <summary>
    /// Terminates a session.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "terminatesession",
    ///   "params": ["A GUID string(The session id)"]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": true
    /// }</code>
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <returns>True if an existing session was removed; false if the session was
    /// not found or had already expired.</returns>
    /// <exception cref="RpcException">Thrown when sessions are disabled.</exception>
    [RpcMethod]
    protected internal virtual JToken TerminateSession(Guid sessionId)
    {
        settings.SessionEnabled.True_Or(RpcError.SessionsDisabled);

        Session? session;
        bool removed;
        lock (sessions)
        {
            removed = sessions.Remove(sessionId, out session);
        }
        if (removed) session?.Dispose();
        return removed;
    }

    /// <summary>
    /// Gets the unclaimed gas of an address.
    /// <para>Request format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "method": "getunclaimedgas",
    ///   "params": ["An UInt160 or Base58Check address"]
    /// }</code>
    /// <para>Response format:</para>
    /// <code>{
    ///   "jsonrpc": "2.0",
    ///   "id": 1,
    ///   "result": {"unclaimed": "An integer in string", "address": "The Base58Check address"}
    /// }</code>
    /// </summary>
    /// <param name="address">The address as a UInt160 or Base58Check address.</param>
    /// <returns>A JSON object containing the unclaimed gas and the address.</returns>
    /// <exception cref="RpcException">
    /// Thrown when the address is invalid.
    /// </exception>
    [RpcMethod]
    protected internal virtual JToken GetUnclaimedGas(Address address)
    {
        var scriptHash = address.ScriptHash;
        var snapshot = system.StoreView;
        using var engine = ApplicationEngine.Create(TriggerType.Application, null, snapshot, settings: system.Settings);
        var unclaimed = NativeContract.NEO.UnclaimedGas(engine, scriptHash, NativeContract.Ledger.CurrentIndex(snapshot) + 1);
        return new JObject()
        {
            ["unclaimed"] = unclaimed.ToString(),
            ["address"] = scriptHash.ToAddress(system.Settings.AddressVersion),
        };
    }

    private static string? GetExceptionMessage(Exception? exception)
    {
        if (exception == null) return null;

        // First unwrap any TargetInvocationException
        var unwrappedException = UnwrapException(exception);

        // Then get the base exception message
        return unwrappedException.GetBaseException().Message;
    }
}
