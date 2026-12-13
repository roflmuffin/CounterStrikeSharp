using System;
using System.Linq;
using System.Threading.Tasks;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using Xunit;

namespace NativeTestsPlugin;

public class CommandTests
{
    private sealed class TestCommand : IDisposable
    {
        private readonly string _name;
        private readonly FunctionReference _handler;

        public TestCommand(string name, Delegate callback)
        {
            _name = name;
            _handler = FunctionReference.Create(callback);
            NativeAPI.AddCommand(name, "description", true, (int)ConCommandFlags.FCVAR_LINKED_CONCOMMAND, _handler);
        }

        public void Dispose()
        {
            NativeAPI.RemoveCommand(_name, _handler);
            FunctionReference.Remove(_handler.Identifier);
        }
    }

    [Fact]
    public async Task AddCommandHandler()
    {
        var calls = 0;
        using (new TestCommand("css_test_native", () => { calls++; }))
        {
            NativeAPI.IssueServerCommand("css_test_native");
            await WaitUntilAsync(() => calls > 0, "css_test_native");
            Assert.Equal(1, calls);
        }

        // Confirm the server processed the second command before checking for no callback.
        var completed = false;
        using var marker = new TestCommand("css_test_done", () => { completed = true; });
        NativeAPI.IssueServerCommand("css_test_native; css_test_done");
        await WaitUntilAsync(() => completed, "the command after css_test_native");
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CanTriggerCommandsWithPublicChatTrigger()
    {
        var calls = 0;
        string[]? arguments = null;
        using var command = new TestCommand("css_test_public_chat", (int playerSlot, IntPtr commandInfo) =>
        {
            var cmd = new CommandInfo(commandInfo, null);
            calls++;
            arguments = Enumerable.Range(0, cmd.ArgCount).Select(cmd.GetArg).ToArray();
        });

        NativeAPI.IssueServerCommand("css_test_public_chat 1 2 3");
        await WaitUntilAsync(() => calls > 0, "css_test_public_chat");
        Assert.Equal(1, calls);
        Assert.Equal(new[] { "css_test_public_chat", "1", "2", "3" }, arguments);
    }

    [Fact]
    public async Task CanTriggerCommandsWithSilentChatTrigger()
    {
        var calls = 0;
        using var command = new TestCommand("css_test_silent_chat", () => { calls++; });

        NativeAPI.IssueServerCommand("css_test_silent_chat");
        await WaitUntilAsync(() => calls > 0, "css_test_silent_chat");
        Assert.Equal(1, calls);

        NativeAPI.IssueServerCommand("say \"!test_silent_chat\"");
        await WaitUntilAsync(() => calls > 1, "the chat trigger for css_test_silent_chat");
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task IssueServerCommand()
    {
        var calls = 0;
        var handler = FunctionReference.Create(() => { calls++; });
        NativeAPI.AddCommandListener("say", handler, true);
        try
        {
            NativeAPI.IssueServerCommand("say Hello, world!");
            await WaitUntilAsync(() => calls > 0, "the say command handler");
            Assert.Equal(1, calls);
        }
        finally
        {
            NativeAPI.RemoveCommandListener("say", handler, true);
            FunctionReference.Remove(handler.Identifier);
        }
    }
}
