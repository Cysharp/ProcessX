using Xunit;
using static ProcessX.Tests.TestSetup;
using static ProcessX.Zx;

namespace ProcessX.Tests;

public class OutputHandlerTest
{
    [Fact]
    public async Task HandlersReplaceCaptureAndEchoIndependently()
    {
        var stdout = Console.Out;
        var stderr = Console.Error;
        var output = new StringWriter();
        var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var command = run($"dotnet {Helper} both out err").Quiet(false);

            var result = await command.OnStdOut(Console.WriteLine).OnStdErr(Console.Error.WriteLine);
            Assert.Empty(result.Lines);
            Assert.Empty(result.ErrorLines);
            Assert.Equal("out" + Environment.NewLine, output.ToString());
            Assert.Equal("err" + Environment.NewLine, error.ToString());

            var handled = new List<string>();
            var onlyOut = await command.OnStdOut(handled.Add);
            Assert.Empty(onlyOut.Lines);
            Assert.Equal("err", onlyOut.StdErr);
            var onlyErr = await command.OnStdErr(handled.Add).Quiet();
            Assert.Equal("out", onlyErr.StdOut);
            Assert.Empty(onlyErr.ErrorLines);
            Assert.Equal(["out", "err"], handled);
            Assert.Equal("out" + Environment.NewLine, output.ToString());
            Assert.Equal("err" + Environment.NewLine + "err" + Environment.NewLine, error.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    [Fact]
    public async Task AwaitsEachHandlerInStreamOrder()
    {
        var output = new List<string>();
        var error = new StringWriter();
        await run($"dotnet {Helper} lines 3")
            .OnStdOut(async line =>
            {
                await Task.Yield();
                output.Add(line);
            })
            .OnStdErr(error.WriteLineAsync);

        Assert.Equal(["0", "1", "2"], output);
        Assert.Equal("0" + Environment.NewLine + "1" + Environment.NewLine + "2" + Environment.NewLine, error.ToString());
    }

    [Fact]
    public async Task ValueTaskLambdasAreAwaitedOnBothStreams()
    {
        var failure = new InvalidOperationException();
        async ValueTask FailAsync(string line)
        {
            await Task.Yield();
            throw failure;
        }

        var command = run($"dotnet {Helper} both out err");
        var stdout = command.OnStdOut(line => FailAsync(line));
        var stderr = command.OnStdErr(line => FailAsync(line));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => stdout.ExecuteAsync()));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => stderr.ExecuteAsync()));
    }

    [Fact]
    public async Task HandledErrorsAreNotRetainedOnFailure()
    {
        var errors = new List<string>();
        var command = run($"dotnet {Helper} exit 7 failed").OnStdErr(errors.Add);
        var ex = await Assert.ThrowsAsync<ProcessErrorException>(() => command.ExecuteAsync());
        Assert.Equal(7, ex.ExitCode);
        Assert.Empty(ex.ErrorOutput);

        var result = await command.NoThrow();
        Assert.Equal(7, result.ExitCode);
        Assert.Empty(result.ErrorLines);
        Assert.Equal(["failed", "failed"], errors);
    }

    [Fact]
    public async Task HandlerFailureStopsRunningProcessEvenWithNoThrow()
    {
        var pid = 0;
        var failure = new InvalidOperationException();
        void Fail(string line)
        {
            pid = int.Parse(line);
            throw failure;
        }

        var command = run($"dotnet {Helper} pid-and-sleep 60000").OnStdOut(Fail).NoThrow().Timeout(10);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteAsync()));
        Assert.NotEqual(0, pid);
        Assert.True(await WaitForProcessExitAsync(pid, TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpstreamHandlerFailureInterruptsRead(bool binary)
    {
        var failure = new InvalidOperationException();
        var pipeline = run($"dotnet {Helper} both out err") | run($"dotnet {Helper} sleep 60000");
        var command = pipeline.Timeout(10).OnStdErr(async _ =>
        {
            await Task.Yield();
            throw failure;
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            binary ? command.ToStreamAsync(Stream.Null) : command.ExecuteAsync());
        Assert.Same(failure, ex);
    }

    [Fact]
    public async Task CancellationInterruptsPendingHandler()
    {
        using var source = new CancellationTokenSource();
        var pending = new TaskCompletionSource();
        var command = run($"dotnet {Helper} pid-and-sleep 60000").Timeout(10).OnStdOut(_ =>
        {
            source.Cancel();
            return pending.Task;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteAsync(source.Token));
    }

    [Fact]
    public async Task BinaryHandlerFailureSurvivesCancellation()
    {
        using var source = new CancellationTokenSource();
        var failure = new InvalidOperationException();
        void Fail(string line)
        {
            source.Cancel();
            throw failure;
        }

        var command = run($"dotnet {Helper} both out err").OnStdErr(Fail);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => command.ToBytesAsync(source.Token)));
    }

    [Fact]
    public async Task TimeoutInterruptsPendingHandlerAfterBinaryOutputEnds()
    {
        var pending = new TaskCompletionSource();
        var command = run($"dotnet {Helper} both out err").OnStdErr(_ => pending.Task).Timeout(2);
        await Assert.ThrowsAsync<TimeoutException>(() => command.ToBytesAsync());
    }

    [Fact]
    public async Task StdErrHandlerWorksWithEnumerationAndBinaryOutput()
    {
        var errors = new List<string>();
        var command = run($"dotnet {Helper} both out err").OnStdErr(errors.Add);
        Assert.Equal(["out"], await command.ToArrayAsync());
        var result = await command.ToStreamAsync(Stream.Null);
        Assert.Empty(result.ErrorLines);
        Assert.Equal(["err", "err"], errors);
    }

    [Fact]
    public async Task PipelineHandlesErrorsFromAllStages()
    {
        var pipeline = run($"dotnet {Helper} both out first") | run($"dotnet {Helper} both last second");
        var errors = new List<string>();
        var result = await pipeline.OnStdErr(async line =>
        {
            await Task.Yield();
            errors.Add(line);
        });
        Assert.Equal(["first", "second"], errors.Order());
        Assert.Empty(result.ErrorLines);
        Assert.Equal("last", result.StdOut);

        var upstream = run($"dotnet {Helper} both out first").OnStdErr(errors.Add);
        var output = new List<string>();
        var piped = await (upstream | run($"dotnet {Helper} upper")).OnStdOut(output.Add).OnStdErr(_ => Assert.Fail());
        Assert.Equal(["OUT"], output);
        Assert.Empty(piped.Lines);
        Assert.Empty(piped.ErrorLines);
        Assert.Equal("first", errors[^1]);
    }

    [Fact]
    public async Task SharedPipelineHandlerStopsAtFirstFailure()
    {
        var failure = new InvalidOperationException();
        var calls = 0;
        var pipeline = run($"dotnet {Helper} both out first") | run($"dotnet {Helper} both last second");
        var command = pipeline.Timeout(10).OnStdErr(async _ =>
        {
            if (Interlocked.Increment(ref calls) != 1) throw new InvalidOperationException();
            await Task.Delay(500); // let the other stage queue its line
            throw failure;
        });

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => command.ExecuteAsync()));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SeparatePipelineHandlersCanRunIndependently()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = run($"dotnet {Helper} both out first").OnStdErr(_ =>
        {
            first.SetResult();
            return second.Task;
        });
        var downstream = run($"dotnet {Helper} both last second").OnStdErr(_ =>
        {
            second.SetResult();
            return first.Task;
        });

        await (upstream | downstream).Timeout(5);
        Assert.True(first.Task.IsCompletedSuccessfully);
        Assert.True(second.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ConflictsAreRejectedBeforeStarting()
    {
        var command = run("nonexistent-output-handler-test").OnStdOut(Console.WriteLine);
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.Inherit().ExecuteAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.ToBytesAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => command.ToArrayAsync().AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => (command | run("cat")).ExecuteAsync());
    }

    [Fact]
    public async Task EarlierLinesCanBeCollectedWhileProcessIsRunning()
    {
        const int count = 20000;
        var seen = 0;
        var samples = new List<WeakReference<string>>();
        void Observe(string line)
        {
            if (line == "100") samples.Add(new(line));
            if (++seen == count * 2)
            {
                // Check while the command still owns its output buffers.
                GC.Collect();
                Assert.Equal(2, samples.Count);
                Assert.All(samples, sample => Assert.False(sample.TryGetTarget(out _)));
            }
        }

        var result = await run($"dotnet {Helper} lines {count}").OnStdOut(Observe).OnStdErr(Observe);
        Assert.Equal(count * 2, seen);
        Assert.Empty(result.Lines);
        Assert.Empty(result.ErrorLines);
    }
}
