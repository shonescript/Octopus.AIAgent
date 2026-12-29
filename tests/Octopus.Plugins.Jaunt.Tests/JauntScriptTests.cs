using System.Text.Json;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

public sealed class JauntScriptTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("const nums = [1, 2, 3]; nums.map(n => n ** 2)", "[1,4,9]")]
    [InlineData("const v = 21; ({ answer: v * 2, ok: true })", """{"answer":42,"ok":true}""")]
    [InlineData("const inc = new Function('n', 'return n + 1'); inc(2)", "3")]
    [InlineData("Promise.resolve(7).then(n => n + 2)", "9")]
    [InlineData("const x = 3;", "")]
    [InlineData("null", "null")]
    [InlineData("false", "false")]
    [InlineData("'  hello\\n'", "  hello\n")]
    public async Task ScriptUsesStandardJavaScriptAndReturnsTheCompletionValue(string code, string expected)
    {
        Assert.Equal(expected, await JauntScript.RunAsync(code, [], NoHost, Token));
    }

    [Fact]
    public async Task ConsoleCombinesPlainTextAndJsonBeforeTheFinalValue()
    {
        const string code = """
            console.log("items", [1, 2], { ok: true });
            console.info(null, undefined);
            console.warn("warning");
            console.debug("debug");
            console.error("error");
            "done"
            """;
        var output = await JauntScript.RunAsync(code, [], NoHost, Token);
        Assert.Equal("items [1,2] {\"ok\":true}\nnull undefined\nwarning\ndebug\nerror\ndone", output);
        Assert.Equal("done", await JauntScript.RunAsync("console.log('done')", [], NoHost, Token));
    }

    [Fact]
    public async Task HostCallsAreSynchronousInScriptAndReceiveOrderedPositionalArguments()
    {
        var calls = new List<(string Name, JsonElement Args)>();
        const string code = """
            const text = read_file('notes.txt');
            const result = write_file({path: 'a b.txt', content: text}, 5, true, null);
            console.log(typeof result, result);
            flush();
            """;
        var output = await JauntScript.RunAsync(code, ["read_file", "write_file", "flush"], async (name, arguments, token) =>
        {
            Assert.Equal(Token, token);
            await Task.Yield();
            calls.Add((name, arguments));
            return name switch
            {
                "read_file" => "中文\n\"quoted\"",
                "write_file" => """{"ok":true}""",
                _ => "complete",
            };
        }, Token);
        Assert.Equal("string {\"ok\":true}\ncomplete", output);
        Assert.Equal(["read_file", "write_file", "flush"], calls.Select(c => c.Name));
        Assert.Equal("notes.txt", Assert.Single(calls[0].Args.EnumerateArray()).GetString());
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""[{"path":"a b.txt","content":"中文\n\"quoted\""},5,true,null]"""), calls[1].Args));
        Assert.Empty(calls[2].Args.EnumerateArray());
    }

    [Fact]
    public async Task NewRealmExposesOnlyExplicitHostFunctions()
    {
        const string first = "globalThis.marker = 42; Array.prototype.marker = true; typeof allowed";
        Assert.Equal("function", await JauntScript.RunAsync(first, ["allowed"], NoHost, Token));
        const string next = """
            [typeof marker, typeof [].marker, typeof allowed, typeof require, typeof process,
             typeof octopus, typeof __oct_post, typeof System, typeof fetch].every(v => v === 'undefined')
            """;
        Assert.Equal("true", await JauntScript.RunAsync(next, [], NoHost, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => JauntScript.RunAsync("import('unknown')", [], NoHost, Token));
    }

    [Theory]
    [InlineData("const = ;", "SyntaxError")]
    [InlineData("throw new Error('bad data')", "bad data")]
    [InlineData("Promise.reject('rejected'); 2", "rejected")]
    [InlineData("while(true) {}", "limit")]
    [InlineData("new ArrayBuffer(100 * 1024 * 1024)", "RangeError")]
    [InlineData("'x'.repeat(150000)", "output")]
    [InlineData("for (let i = 0; i < 1000; i++) console.log('x'.repeat(200))", "output")]
    public async Task ScriptFailuresAreReportedAsInvalidData(string code, string detail)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => JauntScript.RunAsync(code, [], NoHost, Token));
        Assert.Contains(detail, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SourceLengthIsCheckedBeforeCallingTheHost()
    {
        var code = "invoke();" + new string(' ', 128 * 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => JauntScript.RunAsync(code, ["invoke"], NoHost, Token));
    }

    [Fact]
    public async Task SyntaxErrorPreventsEarlierStatementsFromInvokingTheHost()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => JauntScript.RunAsync("invoke(); const = ;", ["invoke"], NoHost, Token));
        Assert.Contains("SyntaxError", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScriptCannotRecoverFromDeniedHostCallEvenInCatchOrFinally()
    {
        var denied = new InvalidDataException("User declined.");
        var calls = new List<string>();
        const string code = "try { request(); } catch (e) { other(); } finally { other(); } other();";
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            JauntScript.RunAsync(code, ["request", "other"], (name, _, _) =>
            {
                calls.Add(name);
                return Task.FromException<string>(denied);
            }, Token));
        Assert.Same(denied, error);
        Assert.Equal(["request"], calls);
    }

    [Fact]
    public async Task UnexpectedHostExceptionsOnlyReachTheCaller()
    {
        var original = new InvalidOperationException("private host detail");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            JauntScript.RunAsync("try { request(); } catch (e) { console.log(e.message); }", ["request"], (_, _, _) => throw original, Token));
        Assert.Same(original, error);
    }

    [Fact]
    public async Task CallerCanCancelDuringHostApproval()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        var run = JauntScript.RunAsync("request()", ["request"], async (_, _, token) =>
        {
            called.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "";
            }
            finally
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), Token);
                finished = true;
            }
        }, stop.Token);
        await called.Task.WaitAsync(Token);
        await stop.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(finished);
        Assert.Equal(stop.Token, error.CancellationToken);
    }

    [Fact]
    public async Task CallerCanCancelAnUnresolvedPromise()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = JauntScript.RunAsync("new Promise(() => ready())", ["ready"], (_, _, _) =>
        {
            called.SetResult();
            return Task.FromResult("");
        }, stop.Token);
        await called.Task.WaitAsync(Token);
        stop.CancelAfter(TimeSpan.FromMilliseconds(100));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(stop.Token, error.CancellationToken);
    }

    [Fact]
    public async Task ApprovalTimeIsExcludedFromTheScriptDeadline()
    {
        var result = await JauntScript.RunAsync("request() + '!'", ["request"], async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5.25), token);
            return "approved";
        }, Token);
        Assert.Equal("approved!", result);
    }

    private static Task<string> NoHost(string name, JsonElement arguments, CancellationToken cancellationToken) =>
        throw new InvalidOperationException($"Unexpected host call {name}.");
}
