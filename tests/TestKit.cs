namespace LegacyAI.Tests;

public sealed class TestSuite
{
    private int _passed;
    private int _failed;
    public async Task Run(string name, Func<Task> test)
    {
        try { await test(); _passed++; Console.WriteLine($"PASS {name}"); }
        catch (Exception ex) { _failed++; Console.Error.WriteLine($"FAIL {name}: {ex}"); }
    }
    public Task Run(string name, Action test) => Run(name, () => { test(); return Task.CompletedTask; });
    public int Finish()
    {
        Console.WriteLine($"{_passed} passed; {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }
    public static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
    public static T Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T ex) { return ex; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T ex) { return ex; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}

public sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "LegacyAI-test-" + Guid.NewGuid().ToString("N"));
    public TemporaryDirectory() => Directory.CreateDirectory(Path);
    public void Dispose() => Directory.Delete(Path, true);
}
