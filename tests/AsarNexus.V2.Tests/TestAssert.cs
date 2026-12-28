namespace AsarNexus.V2.Tests;

public static class TestAssert
{
    public static void True(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message} (expected '{expected}', actual '{actual}')");
    }

    public static async Task ThrowsAsync<T>(Func<Task> action, string message)
        where T : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{message} (threw {ex.GetType().Name} instead of {typeof(T).Name})");
        }

        throw new InvalidOperationException($"{message} (no exception was thrown)");
    }
}
