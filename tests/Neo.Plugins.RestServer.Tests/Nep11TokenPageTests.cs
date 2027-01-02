// Copyright (C) 2015-2026 The Neo Project.
//
// Nep11TokenPageTests.cs file belongs to the neo project and is free
// software distributed under the MIT software license, see the
// accompanying file LICENSE in the main directory of the
// repository or http://www.opensource.org/licenses/mit-license.php
// for more details.
//
// Redistribution and use in source and binary forms with or without
// modifications are permitted.

using Neo.Extensions;
using Neo.Persistence;
using Neo.Plugins.RestServer.Controllers.v1;
using Neo.Plugins.RestServer.Exceptions;
using Neo.Plugins.RestServer.Models.Token;
using Neo.SmartContract;
using Neo.SmartContract.Manifest;
using Neo.SmartContract.Native;
using Neo.VM;
using static Neo.SmartContract.ContractParameterType;

namespace Neo.Plugins.RestServer.Tests;

[TestClass]
public class Nep11TokenPageTests
{
    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public void GetBalancesIncludesOnlyNonzeroNep11Balances(int balance)
    {
        using var system = CreateSystem(balance: balance);
        var controller = CreateController(system);
        var owner = UInt160.Zero;
        var direct = (OkObjectResult)controller.GetNEP11(Asset, owner);
        var expected = (TokenBalanceModel)direct.Value!;
        Assert.AreEqual((System.Numerics.BigInteger)balance, expected.Balance);

        var page = NativeContract.ContractManagement.ListContracts(system.StoreView)
            .TakeWhile(c => c.Hash != Asset).Count() + 1;
        var result = (OkObjectResult)controller.GetBalances(owner, page, size: 1);
        var balances = (IReadOnlyList<TokenBalanceModel>)result.Value!;
        if (balance == 0)
        {
            Assert.IsEmpty(balances);
            return;
        }
        Assert.HasCount(1, balances);
        Assert.AreEqual(Asset, balances[0].ScriptHash);
        Assert.AreEqual(expected.Balance, balances[0].Balance);
        Assert.AreEqual(expected.TotalSupply, balances[0].TotalSupply);
    }

    [TestMethod]
    public void StorageIteratorReturnsPagesWithoutOptionalProperties()
    {
        using var system = CreateSystem();
        var controller = CreateController(system);
        var page = (OkObjectResult)controller.GetNEP11Tokens(Asset, page: 2, size: 1);
        var tokens = (IReadOnlyList<NEP11TokenPropertiesModel>)page.Value!;

        Assert.HasCount(1, tokens);
        Assert.AreEqual("02", tokens[0].TokenId);
        Assert.IsNull(tokens[0].Properties);
        Assert.IsInstanceOfType<NoContentResult>(controller.GetNEP11Tokens(Asset, page: 3, size: 1));
    }

    [TestMethod]
    public void FaultedEnumerationIsNotAnEmptyPage()
    {
        using var system = CreateSystem(fault: true);
        var controller = CreateController(system);
        Assert.ThrowsExactly<ApplicationEngineException>(() => controller.GetNEP11Tokens(Asset));
    }

    private static readonly UInt160 Asset = UInt160.Parse("0x0000000000000000000000000000000000000002");

    private static TokensController CreateController(NeoSystem system) => new(system)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    private static NeoSystem CreateSystem(bool fault = false, int balance = 0)
    {
        var settings = ProtocolSettings.Default with
        {
            StandbyCommittee = System.Collections.Immutable.ImmutableArray.Create(Neo.Cryptography.ECC.ECCurve.Secp256r1.G),
            ValidatorsCount = 1
        };
        var system = new NeoSystem(settings);
        using var snapshot = system.GetSnapshotCache();
        using var script = new ScriptBuilder();
        script.EmitPush(0);
        script.Emit(OpCode.RET);
        var symbol = script.Length;
        script.EmitPush("NFT");
        script.Emit(OpCode.RET);
        var balanceOf = script.Length;
        script.Emit(OpCode.INITSLOT, [0, 1]);
        script.EmitPush(balance);
        script.Emit(OpCode.RET);
        var totalSupply = script.Length;
        script.EmitPush(2);
        script.Emit(OpCode.RET);
        var tokens = script.Length;
        if (fault)
            script.Emit(OpCode.ABORT);
        script.EmitPush((byte)(FindOptions.KeysOnly | FindOptions.RemovePrefix));
        script.EmitPush(new byte[] { 1 });
        script.EmitSysCall(ApplicationEngine.System_Storage_GetReadOnlyContext);
        script.EmitSysCall(ApplicationEngine.System_Storage_Find);
        script.Emit(OpCode.RET);

        var contract = new ContractState
        {
            Id = 123,
            Hash = Asset,
            Nef = new NefFile { Compiler = "test", Source = "", Tokens = [], Script = script.ToArray() },
            Manifest = new ContractManifest
            {
                Name = "TestNFT",
                Groups = [],
                SupportedStandards = ["NEP-11"],
                Permissions = [ContractPermission.DefaultPermission],
                Trusts = WildcardContainer<ContractPermissionDescriptor>.Create(),
                Abi = new ContractAbi
                {
                    Methods =
                    [
                        Method("decimals", 0, Integer),
                        Method("symbol", symbol, ContractParameterType.String),
                        Method("tokens", tokens, InteropInterface),
                        Method("totalSupply", totalSupply, Integer),
                        Method("balanceOf", balanceOf, Integer, Hash160),
                        Method("tokensOf", 0, InteropInterface, Hash160),
                        Method("ownerOf", 0, Hash160, ByteArray),
                        Method("transfer", 0, ContractParameterType.Boolean, Hash160, ByteArray, Any)
                    ],
                    Events = [new ContractEventDescriptor
                    {
                        Name = "Transfer",
                        Parameters = Parameters(Hash160, Hash160, Integer, ByteArray)
                    }]
                }
            }
        };
        contract.Nef.CheckSum = NefFile.ComputeChecksum(contract.Nef);
        snapshot.Add(new KeyBuilder(NativeContract.ContractManagement.Id, 8).Add(Asset), new StorageItem(contract));
        snapshot.Add(new KeyBuilder(contract.Id, 1).Add((byte)1), new StorageItem(new byte[] { 1 }));
        snapshot.Add(new KeyBuilder(contract.Id, 1).Add((byte)2), new StorageItem(new byte[] { 2 }));
        snapshot.Commit();
        return system;
    }

    private static ContractMethodDescriptor Method(string name, int offset, ContractParameterType type,
        params ContractParameterType[] parameters) => new()
        {
            Name = name,
            Offset = offset,
            ReturnType = type,
            Safe = name != "transfer",
            Parameters = Parameters(parameters)
        };

    private static ContractParameterDefinition[] Parameters(params ContractParameterType[] types) =>
        types.Select((type, i) => new ContractParameterDefinition { Name = $"arg{i}", Type = type }).ToArray();
}
