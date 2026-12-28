using System.Diagnostics;

namespace AsarNexus.V2.Tests;

public sealed record TestCase(string Suite, string Name, Func<CancellationToken, Task> Body)
{
    public string DisplayName => $"{Suite}.{Name}";
}

/// <summary>
/// Explicit registry. New suites are added by a single registration call in
/// Program.cs; there is no reflection or assembly scanning to hide cases.
/// </summary>
public sealed class TestRegistry
{
    private readonly List<TestCase> cases = new();

    public IReadOnlyList<TestCase> Cases => cases;

    public void Add(string suite, string name, Func<CancellationToken, Task> body) =>
        cases.Add(new TestCase(suite, name, body));

    public void Add(string suite, string name, Func<Task> body) =>
        Add(suite, name, _ => body());

    public void Add(string suite, string name, Action body) =>
        Add(suite, name, _ =>
        {
            body();
            return Task.CompletedTask;
        });
}

public static class TestRunner
{
    /// <summary>
    /// Summary contract:
    ///   [PASS] &lt;Suite&gt;.&lt;Case&gt; (&lt;ms&gt;ms)
    ///   [FAIL] &lt;Suite&gt;.&lt;Case&gt;: &lt;reason&gt;
    ///   SUMMARY total=&lt;n&gt; passed=&lt;n&gt; failed=&lt;n&gt; result=&lt;PASS|FAIL&gt;
    /// Any failure returns 1; an all-green run returns 0. A filter that selects
    /// nothing is a failure so a mistyped gate cannot pass vacuously.
    /// </summary>
    public static async Task<int> RunAsync(IReadOnlyList<TestCase> cases, string? filter)
    {
        var selected = string.IsNullOrWhiteSpace(filter)
            ? cases.ToList()
            : cases.Where(c => c.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        if (selected.Count == 0)
        {
            Console.WriteLine($"[FAIL] Runner.NoMatchingTests: filter '{filter}' matched 0 tests");
            Console.WriteLine("SUMMARY total=0 passed=0 failed=1 result=FAIL");
            return 1;
        }

        var passed = 0;
        var failed = 0;

        foreach (var test in selected)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await test.Body(CancellationToken.None).ConfigureAwait(false);
                stopwatch.Stop();
                passed++;
                Console.WriteLine($"[PASS] {test.DisplayName} ({stopwatch.ElapsedMilliseconds}ms)");
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                failed++;
                Console.WriteLine($"[FAIL] {test.DisplayName}: {Describe(ex)}");
            }
        }

        var result = failed == 0 ? "PASS" : "FAIL";
        Console.WriteLine(
            $"SUMMARY total={selected.Count} passed={passed} failed={failed} result={result}");
        return failed == 0 ? 0 : 1;
    }

    private static string Describe(Exception ex)
    {
        var message = ex.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length == 0 ? ex.GetType().Name : $"{ex.GetType().Name}: {message}";
    }
}
