using ITDesk.Core;
using Xunit;

namespace ITDesk.Core.Tests;

public class EntryActionsTests
{
    [Fact]
    public void Duplicate_Creates_New_Id_And_Copy_Name()
    {
        var folder = Guid.NewGuid();
        var source = new Entry { Name = "Web01", Type = ConnectionType.Ssh, Host = "web01", FolderId = folder, Version = 7, HasPassword = true, IsFavorite = true };

        var copy = EntryActions.Duplicate(source);

        Assert.NotEqual(source.Id, copy.Id);
        Assert.Equal("Web01 (Kopie)", copy.Name);
        Assert.Equal(folder, copy.FolderId);
        Assert.Equal("web01", copy.Host);
        Assert.Equal(0, copy.Version);
        Assert.False(copy.IsFavorite);
        Assert.Equal("Web01", source.Name);
        Assert.Equal(7, source.Version);
    }

    [Fact]
    public void Duplicate_Does_Not_Share_Mutable_Lists()
    {
        var source = new Entry { Name = "A", Type = ConnectionType.Ssh };
        source.PortForwards.Add(new PortForward { ListenPort = 8080 });
        source.Options["k"] = "v";

        var copy = EntryActions.Duplicate(source);
        copy.PortForwards[0].ListenPort = 9090;
        copy.PortForwards.Add(new PortForward());
        copy.Options["k"] = "x";

        Assert.Single(source.PortForwards);
        Assert.Equal(8080, source.PortForwards[0].ListenPort);
        Assert.Equal("v", source.Options["k"]);
    }

    [Fact]
    public void Collect_Is_Recursive_And_Skips_Credentials()
    {
        var root = new Folder { Name = "Kunde" };
        var sub = new Folder { Name = "Netz", ParentId = root.Id };
        var other = new Folder { Name = "Anderer" };
        var entries = new[]
        {
            new Entry { Name = "b-ssh", Type = ConnectionType.Ssh, FolderId = root.Id },
            new Entry { Name = "a-rdp", Type = ConnectionType.Rdp, FolderId = sub.Id },
            new Entry { Name = "zugang", Type = ConnectionType.Credential, FolderId = root.Id },
            new Entry { Name = "fremd", Type = ConnectionType.Ssh, FolderId = other.Id },
            new Entry { Name = "oben", Type = ConnectionType.Ssh, FolderId = null },
        };

        var result = EntryActions.CollectOpenable(entries, [root, sub, other], root.Id);

        Assert.Equal(["a-rdp", "b-ssh"], result.Select(e => e.Name));
    }

    [Fact]
    public void Collect_Empty_Folder_Returns_Empty()
    {
        var empty = new Folder { Name = "Leer" };
        var result = EntryActions.CollectOpenable([new Entry { Name = "x", Type = ConnectionType.Ssh }], [empty], empty.Id);
        Assert.Empty(result);
    }

    [Theory]
    [InlineData(ConnectionType.Credential, false)]
    [InlineData(ConnectionType.Ssh, true)]
    [InlineData(ConnectionType.Document, true)]
    public void IsOpenable_Excludes_Credentials(ConnectionType type, bool expected) =>
        Assert.Equal(expected, EntryActions.IsOpenable(type));
}
