using System.Runtime.InteropServices;

namespace BeeMemoryBank.Cli.Tests;

/// <summary>Whom a command run as root in the full node's container goes on as.</summary>
public sealed class ContainerUserTests
{
    private static (uint, uint)? Owner(uint uid, uint gid) => (uid, gid);

    private static Func<(uint, uint)?> NotAsked => () => throw new InvalidOperationException("the data folder is not asked");

    [Fact]
    public void The_user_the_entrypoint_wrote_down_is_taken_and_root_stays_root()
    {
        ContainerUser.Target("1654:1654\n", inNodeImage: true, NotAsked).Should().Be((1654u, 1654u));
        ContainerUser.Target("0:0\n", inNodeImage: true, NotAsked).Should().BeNull("the node runs as root");
    }

    [Fact]
    public void Without_the_file_the_owner_of_the_data_folder_is_taken_in_the_node_image_only()
    {
        ContainerUser.Target(null, inNodeImage: true, () => Owner(1000, 1001)).Should().Be((1000u, 1001u), "a container with its own user");
        ContainerUser.Target(null, inNodeImage: true, () => Owner(0, 0)).Should().BeNull();
        ContainerUser.Target(null, inNodeImage: true, () => null).Should().BeNull("there is no data folder to go by");
        ContainerUser.Target(null, inNodeImage: false, NotAsked).Should().BeNull("outside the container nothing changes");
    }

    [Theory]
    [InlineData("")]
    [InlineData("app")]
    [InlineData("1654")]
    [InlineData("-1:0")]
    public void A_damaged_file_stops_the_command(string content)
    {
        var read = () => ContainerUser.Target(content, inNodeImage: true, NotAsked);
        read.Should().Throw<FormatException>();
    }

    private sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "The owner is asked of the Linux C library.";
        }
    }

    [DllImport("libc")]
    private static extern uint geteuid();

    [LinuxFact]
    public void The_owner_of_a_folder_is_read()
    {
        var folder = Path.Combine(Path.GetTempPath(), "bmb_owner_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            ContainerUser.OwnerOf(folder)!.Value.Uid.Should().Be(geteuid());
            ContainerUser.OwnerOf(Path.Combine(folder, "not-there")).Should().BeNull();
        }
        finally { Directory.Delete(folder); }
    }
}
