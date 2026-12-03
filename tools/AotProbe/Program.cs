// AotProbe: prüft, ob alle geplanten Kernbibliotheken unter Native AOT
// kompilieren und laufen. Keine Netzwerkverbindungen; nur lokale Aufrufe.
using System.Diagnostics;
using Dapper;
using Microsoft.Data.Sqlite;
using NSec.Cryptography;

[module: DapperAot]

var results = new List<(string Name, bool Ok, string Info)>();

void Check(string name, Func<string> action)
{
    try { results.Add((name, true, action())); }
    catch (Exception ex) { results.Add((name, false, $"{ex.GetType().Name}: {ex.Message}")); }
}

var sw = Stopwatch.StartNew();

Check("SQLite + Dapper.AOT", () =>
{
    using var db = new SqliteConnection("Data Source=:memory:");
    db.Open();
    db.Execute("CREATE TABLE folders(id TEXT PRIMARY KEY, name TEXT NOT NULL)");
    db.Execute("INSERT INTO folders(id, name) VALUES (@Id, @Name)", new Folder { Id = Guid.CreateVersion7().ToString(), Name = "Kunden" });
    var rows = db.Query<Folder>("SELECT id AS Id, name AS Name FROM folders").AsList();
    return $"{rows.Count} Zeile(n), name={rows[0].Name}";
});

Check("Npgsql (Slim-Builder)", () =>
{
    var b = new Npgsql.NpgsqlSlimDataSourceBuilder("Host=localhost;Database=itdesk;Username=probe;SSL Mode=Require");
    using var ds = b.Build();
    using var cmd = ds.CreateCommand("SELECT 1");
    return $"DataSource ok, SSL Mode={new Npgsql.NpgsqlConnectionStringBuilder(ds.ConnectionString).SslMode}";
});

Check("Microsoft.Data.SqlClient", () =>
{
    var csb = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
    {
        DataSource = "localhost", InitialCatalog = "itdesk", IntegratedSecurity = true,
        Encrypt = Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Strict,
    };
    using var con = new Microsoft.Data.SqlClient.SqlConnection(csb.ConnectionString);
    using var cmd = new Microsoft.Data.SqlClient.SqlCommand("SELECT 1", con);
    return $"Connection-Objekt ok, Encrypt={csb.Encrypt}";
});

Check("NSec Argon2id + AES-256-GCM", () =>
{
    var kdf = PasswordBasedKeyDerivationAlgorithm.Argon2id(new Argon2Parameters { DegreeOfParallelism = 1, MemorySize = 64 * 1024, NumberOfPasses = 3 });
    var salt = new byte[16]; System.Security.Cryptography.RandomNumberGenerator.Fill(salt);
    var t = Stopwatch.StartNew();
    var aead = Aes256Gcm.IsSupported ? AeadAlgorithm.Aes256Gcm : (AeadAlgorithm)AeadAlgorithm.XChaCha20Poly1305;
    using var key = kdf.DeriveKey("Test-Passwort", salt, aead);
    var kdfMs = t.ElapsedMilliseconds;
    var nonce = new byte[aead.NonceSize]; System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);
    var ct = aead.Encrypt(key, nonce, "session-id"u8, "geheim"u8);
    var pt = aead.Decrypt(key, nonce, "session-id"u8, ct) ?? throw new Exception("Entschlüsselung fehlgeschlagen");
    return $"{aead}, Argon2id {kdfMs} ms, Roundtrip={System.Text.Encoding.UTF8.GetString(pt)}";
});

Check("NSec X25519", () =>
{
    using var a = Key.Create(KeyAgreementAlgorithm.X25519);
    return $"Public-Key {a.PublicKey.Size} Byte";
});

Check("SSH.NET", () =>
{
    var ci = new Renci.SshNet.ConnectionInfo("localhost", 22, "probe", new Renci.SshNet.PasswordAuthenticationMethod("probe", "x"));
    using var client = new Renci.SshNet.SshClient(ci);
    return $"Client-Objekt ok, {ci.HostKeyAlgorithms.Count} Host-Key-Algorithmen";
});

Check("IronRDP (native)", () =>
{
    var b = Devolutions.IronRdp.ConfigBuilder.New();
    GC.KeepAlive(b);
    return "ConfigBuilder über native Bibliothek ok";
});

sw.Stop();
foreach (var (name, ok, info) in results)
    Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name,-30} {info}");
Console.WriteLine($"Gesamt: {sw.ElapsedMilliseconds} ms, Working Set: {Environment.WorkingSet / 1024 / 1024} MB");
return results.All(r => r.Ok) ? 0 : 1;

public sealed class Folder
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}
