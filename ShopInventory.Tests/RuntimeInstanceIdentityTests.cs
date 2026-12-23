using System.Diagnostics;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// /api/health reports when the process started. The key rotation scripts compare that with the moment
/// they saved a web.config, to tell a restarted API from the one that was already running.
/// </summary>
public sealed class RuntimeInstanceIdentityTests
{
    [Fact]
    public void The_start_time_is_taken_at_startup_and_not_at_the_first_health_call()
    {
        var program = ReadProgram();

        // A type registration builds it for the first request that asks, hours after the start.
        Assert.Contains("AddSingleton(new RuntimeInstanceIdentity())", program, StringComparison.Ordinal);
        Assert.DoesNotContain("AddSingleton<RuntimeInstanceIdentity>", program, StringComparison.Ordinal);
    }

    [Fact]
    public void It_names_this_process_and_a_time_since_it_started()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new RuntimeInstanceIdentity();

        Assert.Equal(process.Id, identity.ProcessId);
        Assert.InRange(identity.StartedAtUtc, process.StartTime.ToUniversalTime(), DateTime.UtcNow);
    }

    private static string ReadProgram()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ShopInventory.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, "ShopInventory", "Program.cs"));
    }
}
