using BeeMemoryBank.Cli.Commands;
using BeeMemoryBank.Rekey;

namespace BeeMemoryBank.Cli.Tests;

public class RekeyCommandOutputTests
{
    /// <summary>A copy of the old vault holds this node's old identity key, so changing it is the first thing the command says.</summary>
    [Theory]
    [InlineData(RekeyExit.Done)]
    [InlineData(RekeyExit.SwapPending)]
    public void After_a_re_key_the_command_says_first_to_change_the_node_key(RekeyExit exit)
    {
        var stdout = new StringWriter();

        RekeyCommand.WriteOutcome(new RekeyOutcome(exit, "done", "report.json", "The vault was re-keyed."), progressJson: false, stdout, TextWriter.Null);

        var first = stdout.ToString().Split('\n')[0];
        Assert.StartsWith("First", first);
        Assert.Contains("bmb node rekey", first);
    }
}
