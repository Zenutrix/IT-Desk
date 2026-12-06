using ITDesk.Data.Server;

namespace ITDesk.Core.Tests;

/// <summary>Versionssperre der Team-Datenbanken im Client (<c>itdesk.schema_info</c>), siehe docs/UPDATES.md Abschnitt 2.</summary>
[Collection("ClientVersion")]
public class TeamVersionGateTests
{
    private static ClientTooOldException? Check(string? clientVersion, int clientSchema, int minClientSchema, string minAppVersion, int schemaVersion = 2)
    {
        var before = ServerDataSource.ClientVersion;
        try
        {
            ServerDataSource.ClientVersion = clientVersion;
            return new SchemaInfo(schemaVersion, minClientSchema, minAppVersion, "itdesk").ClientTooOld(clientSchema);
        }
        finally
        {
            ServerDataSource.ClientVersion = before;
        }
    }

    [Fact]
    public void Current_client_is_allowed()
    {
        Assert.Null(Check("1.0.0", clientSchema: 2, minClientSchema: 2, minAppVersion: "1.0.0"));
    }

    [Fact]
    public void Beta_of_required_version_is_allowed()
    {
        Assert.Null(Check("0.1.0-beta.1", clientSchema: 2, minClientSchema: 2, minAppVersion: "0.1.0"));
    }

    [Fact]
    public void Newer_schema_alone_does_not_lock_out_during_expand_phase()
    {
        Assert.Null(Check("1.0.0", clientSchema: 2, minClientSchema: 2, minAppVersion: "0.9.0", schemaVersion: 5));
    }

    [Fact]
    public void Too_old_app_version_names_required_version()
    {
        var ex = Check("1.0.0", clientSchema: 2, minClientSchema: 2, minAppVersion: "1.3.0");
        Assert.NotNull(ex);
        Assert.Equal("1.3.0", ex!.RequiredVersion);
        Assert.Contains("1.3.0", ex.Message);
        Assert.Contains("1.0.0", ex.Message);
    }

    [Fact]
    public void Raised_min_client_schema_locks_out_even_without_version_bump()
    {
        var ex = Check("1.0.0", clientSchema: 2, minClientSchema: 3, minAppVersion: "0.9.0");
        Assert.NotNull(ex);
        Assert.Null(ex!.RequiredVersion); // Mindestversion liegt unter der installierten → nicht nennen
        Assert.Contains("neuere IT-Desk-Version", ex.Message);
    }

    [Fact]
    public void Schema_lock_with_matching_min_version_names_it()
    {
        var ex = Check("1.0.0", clientSchema: 2, minClientSchema: 3, minAppVersion: "1.2.0");
        Assert.Equal("1.2.0", ex!.RequiredVersion);
    }

    [Fact]
    public void Unknown_client_version_only_checks_schema()
    {
        Assert.Null(Check(null, clientSchema: 2, minClientSchema: 2, minAppVersion: "9.0.0"));
        Assert.NotNull(Check(null, clientSchema: 1, minClientSchema: 2, minAppVersion: "9.0.0"));
    }

    [Fact]
    public void Legacy_message_api_matches_exception()
    {
        var before = ServerDataSource.ClientVersion;
        try
        {
            ServerDataSource.ClientVersion = "1.0.0";
            var info = new SchemaInfo(2, 2, "2.0.0", "itdesk");
            Assert.Equal(info.ClientTooOld(2)!.Message, info.CheckClient(2));
        }
        finally
        {
            ServerDataSource.ClientVersion = before;
        }
    }
}
