using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using Xunit;
using Xunit.Abstractions;

namespace NativeTestsPlugin;

public class CommandTests(ITestOutputHelper output)
{
    private int _calls;
    private int _tick;
    private int _misses;

    private void Record()
    {
        _calls++;
        _tick = Server.TickCount;
    }

    private async Task Probe(string label, string command, int expected)
    {
        var start = Server.TickCount;
        NativeAPI.IssueServerCommand(command);
        await WaitOneFrame();
        var frame = Server.TickCount;
        var snapshot = _calls;
        if (snapshot != expected) _misses++;
        for (var i = 0; i < 64 && _calls < expected; i++)
            await Server.NextWorldUpdateAsync(() => { });
        output.WriteLine($"[DEBUG-cb] {label} start={start} frame={frame} snapshot={snapshot} callback={_tick} count={_calls} expected={expected}");
        Assert.Equal(expected, _calls);
    }

    [Fact]
    public async Task AddCommandHandler()
    {
        var handler = FunctionReference.Create(Record);
        NativeAPI.AddCommand("css_test_native", "description", true, (int)ConCommandFlags.FCVAR_LINKED_CONCOMMAND, handler);
        try
        {
            await Probe("native", "css_test_native", 1);
        }
        finally
        {
            NativeAPI.RemoveCommand("css_test_native", handler);
        }
        var done = false;
        var marker = FunctionReference.Create(() => { done = true; });
        NativeAPI.AddCommand("css_test_done", "description", true, (int)ConCommandFlags.FCVAR_LINKED_CONCOMMAND, marker);
        try
        {
            NativeAPI.IssueServerCommand("css_test_native; css_test_done");
            await WaitOneFrame();
            output.WriteLine($"[DEBUG-cb] removed done={done} count={_calls}");
            await WaitUntilAsync(() => done, "the follow-up command");
            Assert.Equal(1, _calls);
            Assert.Equal(0, _misses);
        }
        finally
        {
            NativeAPI.RemoveCommand("css_test_done", marker);
            FunctionReference.Remove(handler.Identifier);
            FunctionReference.Remove(marker.Identifier);
        }
    }

    [Fact]
    public async Task CanTriggerCommandsWithPublicChatTrigger()
    {
        var valid = 0;
        var callback = FunctionReference.Create((int playerSlot, IntPtr commandInfo) =>
        {
            Record();
            var cmd = new CommandInfo(commandInfo, null);
            if (cmd.ArgCount == 4 && cmd.GetArg(0) == "css_test_public_chat" && cmd.GetArg(1) == "1" &&
                cmd.GetArg(2) == "2" && cmd.GetArg(3) == "3") valid++;
        });
        NativeAPI.AddCommand("css_test_public_chat", "description", true, (int)ConCommandFlags.FCVAR_LINKED_CONCOMMAND, callback);
        try
        {
            for (var trial = 1; trial <= 12; trial++)
            {
                await Probe("public", "css_test_public_chat 1 2 3", trial);
                Assert.Equal(trial, valid);
            }
            Assert.Equal(0, _misses);
        }
        finally
        {
            NativeAPI.RemoveCommand("css_test_public_chat", callback);
            FunctionReference.Remove(callback.Identifier);
        }
    }

    [Fact]
    public async Task CanTriggerCommandsWithSilentChatTrigger()
    {
        var handler = FunctionReference.Create(Record);
        NativeAPI.AddCommand("css_test_silent_chat", "description", true, (int)ConCommandFlags.FCVAR_LINKED_CONCOMMAND, handler);
        try
        {
            for (var trial = 1; trial <= 12; trial++)
            {
                await Probe("direct", "css_test_silent_chat", 2 * trial - 1);
                await Probe("chat", "say \"!test_silent_chat\"", 2 * trial);
            }
            Assert.Equal(0, _misses);
        }
        finally
        {
            NativeAPI.RemoveCommand("css_test_silent_chat", handler);
            FunctionReference.Remove(handler.Identifier);
        }
    }

    [Fact]
    public async Task IssueServerCommand()
    {
        var handler = FunctionReference.Create(Record);
        NativeAPI.AddCommandListener("say", handler, true);
        try
        {
            for (var trial = 1; trial <= 12; trial++)
                await Probe("say", "say Hello, world!", trial);
            Assert.Equal(0, _misses);
        }
        finally
        {
            NativeAPI.RemoveCommandListener("say", handler, true);
            FunctionReference.Remove(handler.Identifier);
        }
    }
}
