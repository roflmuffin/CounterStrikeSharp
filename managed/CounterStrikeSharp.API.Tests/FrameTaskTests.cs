using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Plugin;
using Microsoft.Extensions.Logging;
using Moq;

namespace CounterStrikeSharp.API.Tests;

public class FrameTaskTests
{
    private sealed class RecordingLogger : ILogger
    {
        public List<Exception?> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errors.Add(exception);
        }
    }

    private static RecordingLogger CreateApplication()
    {
        var logger = new RecordingLogger();
        var loggerFactory = new Mock<ILoggerFactory>();
        loggerFactory.Setup(x => x.CreateLogger(It.IsAny<string>())).Returns(logger);
        _ = new Application(loggerFactory.Object, null!, null!, null!, null!, null!, null!, null!, null!);

        return logger;
    }

    [Fact]
    public void NextFrame_LogsCallbackException()
    {
        var logger = CreateApplication();
        var exception = new InvalidOperationException();
        var nextCalled = false;

        Server.NextFrame(() => throw exception);
        Server.NextFrame(() => nextCalled = true);
        Server.OnTick();

        Assert.Same(exception, Assert.Single(logger.Errors));
        Assert.True(nextCalled);
    }

    [Fact]
    public void NextWorldUpdate_LogsCallbackException()
    {
        var logger = CreateApplication();
        var exception = new InvalidOperationException();
        var nextCalled = false;

        Server.NextWorldUpdate(() => throw exception);
        Server.NextWorldUpdate(() => nextCalled = true);
        Server.OnWorldUpdate();

        Assert.Same(exception, Assert.Single(logger.Errors));
        Assert.True(nextCalled);
    }

    [Fact]
    public void NextFrame_DoesNotLogPluginTermination()
    {
        var logger = CreateApplication();

        Server.NextFrame(() => throw new PluginTerminationException("test"));
        Server.OnTick();

        Assert.Empty(logger.Errors);
    }

    [Fact]
    public void NextFrameAsync_PassesCallbackExceptionToTask()
    {
        var logger = CreateApplication();
        var exception = new InvalidOperationException();

        var task = Server.NextFrameAsync(() => throw exception);
        Server.OnTick();

        Assert.True(task.IsFaulted);
        Assert.Same(exception, task.Exception!.InnerException);
        Assert.Empty(logger.Errors);
    }
}
