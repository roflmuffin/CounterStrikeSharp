using System.Linq;
using System.Runtime.InteropServices;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Memory;
using Moq;
using Xunit;

public class ListenerTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task CanRegisterAndDeregisterListeners()
    {
        int callCount = 0;
        var callback = FunctionReference.Create((int playerSlot, string name, string ipAddress) =>
        {
            Assert.NotNull(ipAddress);
            Assert.NotEmpty(name);
            Assert.Equal("127.0.0.1", ipAddress);
            callCount++;
        });

        NativeAPI.IssueServerCommand("bot_quota 0; bot_quota_mode normal");
        await WaitOneFrame();

        NativeAPI.AddListener("OnClientConnect", callback);

        // Test hooking
        NativeAPI.IssueServerCommand("bot_kick");
        NativeAPI.IssueServerCommand("bot_add");
        await WaitOneFrame();
        await WaitOneFrame();

        Assert.Equal(1, callCount);
        NativeAPI.RemoveListener("OnClientConnect", callback);

        // Test unhooking
        NativeAPI.IssueServerCommand("bot_kick");
        NativeAPI.IssueServerCommand("bot_add");
        await WaitOneFrame();
        await WaitOneFrame();
        Assert.Equal(1, callCount);

        NativeAPI.IssueServerCommand("bot_quota 1");
    }

    [Fact]
    public async Task EntityListenersAreFired()
    {
        var createMock = new Mock<Action<IntPtr>>();
        createMock.Setup(s => s(It.IsAny<IntPtr>())).Callback<IntPtr>((entityPtr) =>
        {
            var entity = new CBaseEntity(entityPtr);
            Assert.Equal("prop_dynamic", entity.DesignerName);
        });
        var createCallback = FunctionReference.Create(createMock.Object);

        var deleteMock = new Mock<Action<IntPtr>>();
        deleteMock.Setup(s => s(It.IsAny<IntPtr>())).Callback<IntPtr>((entityPtr) =>
        {
            var entity = new CBaseEntity(entityPtr);
            Assert.Equal("prop_dynamic", entity.DesignerName);
        });
        var deleteCallback = FunctionReference.Create(deleteMock.Object);

        try
        {
            NativeAPI.AddListener("OnEntityCreated", createCallback);
            NativeAPI.AddListener("OnEntityDeleted", deleteCallback);

            var ent = Utilities.CreateEntityByName<CBaseModelEntity>("prop_dynamic");
            await WaitOneFrame();

            Assert.Single(createMock.Invocations);

            ent.Remove();
            await WaitOneFrame();

            Assert.Single(deleteMock.Invocations);
        }
        finally
        {
            NativeAPI.RemoveListener("OnEntityCreated", createCallback);
            NativeAPI.RemoveListener("OnEntityDeleted", deleteCallback);
        }
    }

    [Fact(Skip = "Damage func broken")]
    public async Task TakeDamageListenersAreFired()
    {
        int preCallCount = 0;
        int postCallCount = 0;

        var preCallback = FunctionReference.Create((IntPtr entityPtr, IntPtr damageInfoPtr) => { preCallCount++; });

        var postCallback = FunctionReference.Create((IntPtr entityPtr, IntPtr damageInfoPtr) => { postCallCount++; });

        try
        {
            NativeAPI.AddListener("OnEntityTakeDamagePre", preCallback);
            NativeAPI.AddListener("OnEntityTakeDamagePost", postCallback);

            // Spawn a bot and deal damage to it
            NativeAPI.IssueServerCommand("bot_kick");
            NativeAPI.IssueServerCommand("bot_add");
            await WaitOneFrame();

            var player = Utilities.GetPlayers().FirstOrDefault(p => p.IsBot);
            var playerHealth = player.PlayerPawn.Value.Health;
            DealDamageFunc(player, player, 10);

            await WaitOneFrame();
            Assert.Equal(playerHealth - 10, player.PlayerPawn.Value.Health);

            Assert.Equal(1, preCallCount);
            Assert.Equal(1, postCallCount);
        }
        finally
        {
            NativeAPI.RemoveListener("OnEntityTakeDamagePre", preCallback);
            NativeAPI.RemoveListener("OnEntityTakeDamagePost", postCallback);
        }
    }

    [Fact]
    public async Task Listener_ConVarChanged()
    {
        var missed = 0;
        for (var trial = 1; trial <= 8; trial++)
        {
            var convar = new ConVar<float>($"css_itest_cvar_{Guid.NewGuid():N}", "Test ConVar", 0);

            var matching = 0;
            var other = 0;
            var methodCallback = FunctionReference.Create((ushort index) =>
            {
                if (index == convar.AccessIndex) matching++;
                else other++;
            });

            try
            {
                NativeAPI.AddListener("OnConVarChanged", methodCallback);
                await WaitOneFrame();
                var start = Server.TickCount;
                NativeAPI.IssueServerCommand($"{convar.Name} 1");
                await WaitOneFrame();
                var first = matching + other;
                output.WriteLine($"[DEBUG-cvar] trial={trial} start={start} frame={Server.TickCount} value={convar.Value} matching={matching} other={other} index={convar.AccessIndex} lookup={ConVar<float>.Find(convar.Name)?.AccessIndex}");
                for (var i = 0; i < 16 && matching == 0; i++)
                {
                    await Server.NextWorldUpdateAsync(() => { });
                    output.WriteLine($"[DEBUG-cvar] update={Server.TickCount} value={convar.Value} matching={matching} other={other}");
                }
                if (matching == 0)
                {
                    convar.Value = 2;
                    output.WriteLine($"[DEBUG-cvar] direct write 2 value={convar.Value} matching={matching} other={other}");
                }
                if (first != 1) missed++;
            }
            finally
            {
                NativeAPI.RemoveListener("OnConVarChanged", methodCallback);
                convar.Delete();
            }
        }
        Assert.Equal(0, missed);
    }

    [Fact(Skip = "Damage func broken")]
    public async Task TakeDamageListenerCanBeCancelled()
    {
        int preCallCount = 0;
        int postCallCount = 0;

        Listeners.OnEntityTakeDamagePre preCallback = (entityPtr, damageInfoPtr) =>
        {
            preCallCount++;
            return HookResult.Stop;
        };

        Listeners.OnEntityTakeDamagePre secondCallback = (entityPtr, damageInfoPtr) =>
        {
            preCallCount++;
            return HookResult.Continue;
        };

        Listeners.OnEntityTakeDamagePost postCallback = (entity, damageInfo, damageResult) => { postCallCount++; };

        try
        {
            NativeAPI.AddListener("OnEntityTakeDamagePre", preCallback);
            NativeAPI.AddListener("OnEntityTakeDamagePre", secondCallback);
            NativeAPI.AddListener("OnEntityTakeDamagePost", postCallback);

            // Spawn a bot and deal damage to it
            NativeAPI.IssueServerCommand("bot_kick");
            NativeAPI.IssueServerCommand("bot_add");
            await WaitOneFrame();

            var player = Utilities.GetPlayers().FirstOrDefault(p => p.IsBot);
            var playerHealth = player.PlayerPawn.Value.Health;
            DealDamageFunc(player, player, 10);

            await WaitOneFrame();
            Assert.Equal(player.PlayerPawn.Value.Health, playerHealth);

            Assert.Equal(1, preCallCount);
            Assert.Equal(0, postCallCount);
        }
        finally
        {
            NativeAPI.RemoveListener("OnEntityTakeDamagePre", preCallback);
            NativeAPI.RemoveListener("OnEntityTakeDamagePre", secondCallback);
            NativeAPI.RemoveListener("OnEntityTakeDamagePost", postCallback);
        }
    }

    private static void DealDamageFunc(CCSPlayerController attacker, CCSPlayerController victim, int damage,
        object data = null, DamageTypes_t type = DamageTypes_t.DMG_ENERGYBEAM)
    {
        var size = Schema.GetClassSize("CTakeDamageInfo");
        var ptr = Marshal.AllocHGlobal(size);

        for (var i = 0; i < size; i++)
            Marshal.WriteByte(ptr, i, 0);

        var damageInfo = new CTakeDamageInfo(ptr);
        var attackerInfo = new AttackerInfo_t()
        {
            AttackerPawn = attacker.Pawn.Raw, AttackerPlayerSlot = attacker.Slot,
            IsPawn = true, NeedInit = true,
        };

        Marshal.StructureToPtr(attackerInfo, new IntPtr(ptr.ToInt64() + 0x88), false);

        if (attacker.Team == victim.Team)
            attacker = victim;

        Schema.SetSchemaValue(damageInfo.Handle, "CTakeDamageInfo", "m_hInflictor",
            attacker.PawnIsAlive ? attacker.Pawn.Raw : attacker.PlayerPawn.Raw);
        Schema.SetSchemaValue(damageInfo.Handle, "CTakeDamageInfo", "m_hAttacker", attacker.Pawn.Raw);

        damageInfo.Damage = damage;
        damageInfo.BitsDamageType = type;
        if (type == DamageTypes_t.DMG_ENERGYBEAM)
            damageInfo.DamageFlags = TakeDamageFlags_t.DFLAG_IGNORE_ARMOR;

        size = Schema.GetClassSize("CTakeDamageResult");
        var ptr2 = Marshal.AllocHGlobal(size);

        for (var i = 0; i < size; i++)
            Marshal.WriteByte(ptr2, i, 0);

        var damageResult = new CTakeDamageResult(ptr2);
        Schema.SetSchemaValue(damageResult.Handle, "CTakeDamageResult", "m_pOriginatingInfo", damageInfo.Handle);

        damageResult.HealthBefore = victim.PlayerPawn.Value.Health;
        damageResult.HealthLost = damage;
        damageResult.DamageDealt = damage;
        damageResult.PreModifiedDamage = damage;
        damageResult.TotalledHealthLost = damage;
        damageResult.TotalledDamageDealt = damage;
        damageResult.WasDamageSuppressed = false;

        VirtualFunctions.CBaseEntity_TakeDamageOldFunc.Invoke(victim.Pawn.Value, damageInfo, damageResult);
        Marshal.FreeHGlobal(ptr);
        Marshal.FreeHGlobal(ptr2);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct AttackerInfo_t
{
    public bool NeedInit;
    public bool IsPawn;
    public bool IsWorld;
    public uint AttackerPawn;
    public int AttackerPlayerSlot;
    public int TeamChecked;
    public int Team;
};
