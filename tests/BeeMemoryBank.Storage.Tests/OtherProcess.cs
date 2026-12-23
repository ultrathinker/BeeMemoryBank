using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// A second process over the same database file, with the same SQLite library: this test assembly started again with a job in the environment.
/// SQLite's locks between processes are what is under test, and one process cannot stand for two. The job runs from a module initializer and ends
/// the process; without the job variable (the test run itself) it does nothing.
/// </summary>
internal static class OtherProcess
{
    private const string JobVariable = "BMB_TEST_OTHER_PROCESS_JOB";
    private const string DatabaseVariable = "BMB_TEST_OTHER_PROCESS_DB";
    private const string WriteJob = "write:";
    private const string HoldJob = "hold";

#pragma warning disable CA2255 // the one place a test assembly needs code before its (generated, empty) entry point
    [ModuleInitializer]
    internal static void RunIfAsked()
#pragma warning restore CA2255
    {
        var job = Environment.GetEnvironmentVariable(JobVariable);
        if (job is null) return;
        try
        {
            using var connection = new SqliteConnection($"Data Source={Environment.GetEnvironmentVariable(DatabaseVariable)};Pooling=False");
            connection.Open();
            if (job.StartsWith(WriteJob, StringComparison.Ordinal))
            {
                Run(connection, "PRAGMA busy_timeout=5000");
                Run(connection, $"INSERT INTO t(who) VALUES ('{job[WriteJob.Length..]}')");
            }
            else
            {
                // Exclusive mode: the write lock on the database file stays until this process closes it.
                Run(connection, "PRAGMA locking_mode=EXCLUSIVE");
                Run(connection, "BEGIN EXCLUSIVE");
                Run(connection, "INSERT INTO t(who) VALUES ('holder')");
                Run(connection, "COMMIT");
                Console.Out.WriteLine("held");
                Console.Out.Flush();
                Console.In.ReadLine();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            Environment.Exit(1);
        }
        Environment.Exit(0);
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Another process inserts one row and closes, as a command line beside a running node does.</summary>
    public static void Write(string database, string who)
    {
        using var process = Start(database, WriteJob + who);
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(60_000).Should().BeTrue("the other process ends");
        process.ExitCode.Should().Be(0, error);
    }

    /// <summary>Another process takes SQLite's exclusive lock on the database and keeps it until the handle is disposed.</summary>
    public static IDisposable HoldExclusively(string database)
    {
        var process = Start(database, HoldJob);
        var line = process.StandardOutput.ReadLine();
        if (line != "held")
        {
            var error = process.StandardError.ReadToEnd();
            process.Kill(entireProcessTree: true);
            process.Dispose();
            throw new InvalidOperationException("The other process did not take the lock: " + line + " " + error);
        }
        return new Holder(process);
    }

    private static Process Start(string database, string job)
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path ? path : "dotnet";
        var start = new ProcessStartInfo(host)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(typeof(OtherProcess).Assembly.Location);
        start.Environment[JobVariable] = job;
        start.Environment[DatabaseVariable] = database;
        return Process.Start(start)!;
    }

    private sealed class Holder(Process process) : IDisposable
    {
        public void Dispose()
        {
            process.StandardInput.WriteLine("release");
            if (!process.WaitForExit(30_000)) process.Kill(entireProcessTree: true);
            process.Dispose();
        }
    }
}
