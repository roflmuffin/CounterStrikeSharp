using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Events;
using System.Threading.Tasks;
using Xunit;

namespace NativeTestsPlugin;

public class GameEventTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task CanRegisterAndDeregisterEventHandlers()
    {
        var observed = 0;
        var adds = 0;
        var calls = 0;
        var valid = 0;
        var misses = 0;
        var addTick = 0;
        var eventTick = 0;
        var callback = FunctionReference.Create((EventPlayerConnect e) =>
        {
            calls++;
            if (e != null && !string.IsNullOrEmpty(e.Name) && e.Bot) valid++;
        });
        var observer = FunctionReference.Create(() => { observed++; eventTick = Server.TickCount; });
        var add = FunctionReference.Create(() => { adds++; addTick = Server.TickCount; });
        async Task Probe(int expected)
        {
            var start = Server.TickCount;
            NativeAPI.IssueServerCommand("bot_kick");
            NativeAPI.IssueServerCommand("bot_add");
            await WaitOneFrame();
            await WaitOneFrame();
            var frame = Server.TickCount;
            var snapshot = observed;
            if (snapshot != expected) misses++;
            for (var i = 0; i < 128 && (observed < expected || adds < expected); i++)
                await Server.NextWorldUpdateAsync(() => { });
            output.WriteLine($"[DEBUG-cb] connect start={start} frame={frame} snapshot={snapshot} add={addTick} adds={adds} callback={eventTick} count={observed} expected={expected} calls={calls} valid={valid}");
            Assert.Equal(expected, observed);
        }

        NativeAPI.AddCommandListener("bot_add", add, true);
        try
        {
            NativeAPI.IssueServerCommand("bot_quota 0; bot_quota_mode normal");
            await WaitOneFrame();
            NativeAPI.HookEvent("player_connect", observer, true);
            try
            {
                for (var trial = 1; trial <= 10; trial++)
                {
                    NativeAPI.HookEvent("player_connect", callback, true);
                    try
                    {
                        await Probe(2 * trial - 1);
                        Assert.Equal(trial, calls);
                        Assert.Equal(trial, valid);
                    }
                    finally
                    {
                        NativeAPI.UnhookEvent("player_connect", callback, true);
                    }
                    await Probe(2 * trial);
                    Assert.Equal(trial, calls);
                }
                Assert.Equal(0, misses);
            }
            finally
            {
                NativeAPI.UnhookEvent("player_connect", observer, true);
            }
        }
        finally
        {
            NativeAPI.RemoveCommandListener("bot_add", add, true);
            FunctionReference.Remove(add.Identifier);
            FunctionReference.Remove(observer.Identifier);
            FunctionReference.Remove(callback.Identifier);
            NativeAPI.IssueServerCommand("bot_quota 5");
        }
    }

    [Fact]
    public void CreateEvent_ReturnsValidPointer()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        try
        {
            Assert.NotEqual(IntPtr.Zero, eventPtr);
        }
        finally
        {
            if (eventPtr != IntPtr.Zero)
            {
                NativeAPI.FreeEvent(eventPtr);
            }
        }
    }

    [Fact]
    public void GetEventName_ReturnsCorrectName()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        try
        {
            Assert.NotEqual(IntPtr.Zero, eventPtr);

            var eventName = NativeAPI.GetEventName(eventPtr);

            Assert.Equal("player_hurt", eventName);
        }
        finally
        {
            if (eventPtr != IntPtr.Zero)
            {
                NativeAPI.FreeEvent(eventPtr);
            }
        }
    }

    [Fact]
    public void SetAndGetEventBool_Works()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        try
        {
            Assert.NotEqual(IntPtr.Zero, eventPtr);

            NativeAPI.SetEventBool(eventPtr, "blind", true);
            var result = NativeAPI.GetEventBool(eventPtr, "blind");

            Assert.True(result);
        }
        finally
        {
            if (eventPtr != IntPtr.Zero)
            {
                NativeAPI.FreeEvent(eventPtr);
            }
        }
    }

    [Fact]
    public void SetAndGetEventInt_Works()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        try
        {
            Assert.NotEqual(IntPtr.Zero, eventPtr);

            var testValue = 42;
            NativeAPI.SetEventInt(eventPtr, "health", testValue);
            var result = NativeAPI.GetEventInt(eventPtr, "health");

            Assert.Equal(testValue, result);
        }
        finally
        {
            if (eventPtr != IntPtr.Zero)
            {
                NativeAPI.FreeEvent(eventPtr);
            }
        }
    }

    [Fact]
    public void SetAndGetEventFloat_Works()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        try
        {
            Assert.NotEqual(IntPtr.Zero, eventPtr);

            var testValue = 3.14f;
            NativeAPI.SetEventFloat(eventPtr, "dmg_health", testValue);
            var result = NativeAPI.GetEventFloat(eventPtr, "dmg_health");

            Assert.Equal(testValue, result, 3);
        }
        finally
        {
            if (eventPtr != IntPtr.Zero)
            {
                NativeAPI.FreeEvent(eventPtr);
            }
        }
    }

    [Fact]
    public void SetAndGetEventString_Works()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        try
        {
            Assert.NotEqual(IntPtr.Zero, eventPtr);

            var testValue = "test_weapon";
            NativeAPI.SetEventString(eventPtr, "weapon", testValue);
            var result = NativeAPI.GetEventString(eventPtr, "weapon");

            Assert.Equal(testValue, result);
        }
        finally
        {
            if (eventPtr != IntPtr.Zero)
            {
                NativeAPI.FreeEvent(eventPtr);
            }
        }
    }

    [Fact]
    public void SetAndGetEventUint64_Works()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        try
        {
            Assert.NotEqual(IntPtr.Zero, eventPtr);

            ulong testValue = 76561198012345678UL;
            NativeAPI.SetEventUint64(eventPtr, "attacker_pawn", testValue);
            var result = NativeAPI.GetEventUint64(eventPtr, "attacker_pawn");

            Assert.Equal(testValue, result);
        }
        finally
        {
            if (eventPtr != IntPtr.Zero)
            {
                NativeAPI.FreeEvent(eventPtr);
            }
        }
    }

    [Fact]
    public void FreeEvent_DoesNotThrow()
    {
        var eventPtr = NativeAPI.CreateEvent("player_hurt", true);

        Assert.NotEqual(IntPtr.Zero, eventPtr);

        var exception = Record.Exception(() => NativeAPI.FreeEvent(eventPtr));

        Assert.Null(exception);
    }

    [Fact]
    public void GameEvent_HighLevelApi_Works()
    {
        var gameEvent = new GameEvent("player_hurt", true);

        try
        {
            Assert.NotNull(gameEvent);
            Assert.NotEqual(IntPtr.Zero, gameEvent.Handle);

            gameEvent.Set("health", 75);
            var health = gameEvent.Get<int>("health");

            Assert.Equal(75, health);
        }
        finally
        {
            gameEvent.Free();
        }
    }
}
