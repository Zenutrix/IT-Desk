using System.Security.Cryptography;
using System.Text;
using ITDesk.Data.Server;
using Npgsql;

namespace ITDesk.Data.PostgreSql;

/// <summary>
/// Schema <c>itdesk</c> in einer PostgreSQL-Datenbank. Änderungen kommen ausschließlich als neue, nummerierte Migration
/// dazu (nie bestehende ändern – die Prüfsumme wird kontrolliert). Rollen-Namen hängen an der Datenbank, damit mehrere
/// IT-Desk-Datenbanken auf einem Server getrennt bleiben (Rollen gelten serverweit).
/// </summary>
public static class PgSchema
{
    /// <summary>Schema-Stand, den dieses Programm erwartet und anlegen kann.</summary>
    public const int CurrentVersion = 12;

    /// <summary>Schema-Stand, den dieser Client dem Server meldet (Versionssperre per Row-Level-Security).</summary>
    public const int ClientSchema = 6;

    /// <summary>Mindestversion des Programms für Datenbanken mit diesem Schema (Contract-Phase, docs/UPDATES.md).</summary>
    public const string MinAppVersion = "0.1.0";

    /// <summary>Mindestversion von PostgreSQL.</summary>
    public const int MinServerVersionNum = 140000;

    internal const long MigrationLockKey = 0x4954_4453_4D49_4752; // "ITDSMIGR"
    internal const long VaultLockKey = 0x4954_4453_5641_554C;     // "ITDSVAUL"
    internal const long AuditLockKey = 0x4954_4453_4155_4454;     // "ITDSAUDT"

    public sealed record RoleNames(string Prefix)
    {
        public string Admin => Prefix + "_admin";
        public string User => Prefix + "_user";
        public string ReadOnly => Prefix + "_readonly";

        public string For(ServerRole role) => role switch { ServerRole.Admin => Admin, ServerRole.User => User, _ => ReadOnly };
    }

    /// <summary>Rollen-Präfix für eine Datenbank, z. B. <c>itd_itdesk</c>.</summary>
    public static RoleNames RolesFor(string database)
    {
        var sb = new StringBuilder("itd_");
        foreach (var c in database.ToLowerInvariant())
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' ? c : '_');
        var prefix = sb.ToString();
        return new RoleNames(prefix.Length > 40 ? prefix[..40] : prefix);
    }

    internal sealed record Migration(int Version, string Template)
    {
        public string Checksum => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Template.ReplaceLineEndings("\n"))))[..16];
    }

    internal static readonly Migration[] Migrations = [new(1, Migration1), new(2, Migration2), new(3, Migration3), new(4, Migration4), new(5, Migration5), new(6, Migration6), new(7, Migration7), new(8, Migration8), new(9, Migration9), new(10, Migration10), new(11, Migration11), new(12, Migration12)];

    /// <summary>SQL einer Migration mit eingesetzten Rollen- und Datenbanknamen.</summary>
    internal static string Render(string template, string database, RoleNames roles) => template
        .Replace("{{DB}}", Ident(database))
        .Replace("{{ADMIN}}", Ident(roles.Admin))
        .Replace("{{USER}}", Ident(roles.User))
        .Replace("{{READONLY}}", Ident(roles.ReadOnly))
        .Replace("{{ADMIN_LIT}}", Literal(roles.Admin))
        .Replace("{{USER_LIT}}", Literal(roles.User))
        .Replace("{{READONLY_LIT}}", Literal(roles.ReadOnly))
        .Replace("{{PREFIX_LIT}}", Literal(roles.Prefix))
        .Replace("{{MIN_APP_VERSION}}", Literal(MinAppVersion))
        .Replace("{{AUDIT_LOCK}}", AuditLockKey.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Spielt fehlende Migrationen ein (mit Sperre, damit zwei Clients nicht gleichzeitig migrieren).</summary>
    /// <param name="upToVersion">Nur für Tests: höchstens bis zu diesem Stand einspielen (ältere Datenbank nachstellen).</param>
    internal static async Task MigrateAsync(NpgsqlConnection conn, string database, IProgress<string>? progress, CancellationToken ct, int? upToVersion = null)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecAsync(conn, tx, $"SELECT pg_advisory_xact_lock({MigrationLockKey})", ct);

        var applied = new Dictionary<int, string>();
        if (await ScalarAsync<bool>(conn, tx, "SELECT to_regclass('itdesk.migrations') IS NOT NULL", ct))
        {
            await using var cmd = new NpgsqlCommand("SELECT version, checksum FROM itdesk.migrations", conn, tx);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) applied[r.GetInt32(0)] = r.GetString(1);
        }

        // Neuere Datenbank als dieses Programm: nichts anfassen (ein altes Programm darf ein neueres Schema nie verändern).
        if (applied.Count > 0 && applied.Keys.Max() > Migrations[^1].Version)
            throw new DataSourceSetupException($"Die Datenbank hat Schema-Stand {applied.Keys.Max()}, dieses Programm kennt nur bis {Migrations[^1].Version}. Bitte zuerst IT-Desk aktualisieren – an der Datenbank wurde nichts verändert.");

        RoleNames roles;
        if (applied.Count > 0)
            roles = new RoleNames(await ScalarAsync<string>(conn, tx, "SELECT role_prefix FROM itdesk.schema_info WHERE id = 1", ct));
        else
            roles = RolesFor(database);

        foreach (var m in Migrations)
        {
            if (upToVersion is { } max && m.Version > max) break;
            if (applied.TryGetValue(m.Version, out var sum))
            {
                if (sum != m.Checksum)
                    throw new DataSourceSetupException($"Migration {m.Version} auf dem Server weicht von dieser Programmversion ab (Prüfsumme). Bitte nicht manuell am Schema ändern.");
                continue;
            }
            progress?.Report($"Schema-Stand {m.Version} wird eingerichtet …");
            await ExecAsync(conn, tx, Render(m.Template, database, roles), ct);
            await using var ins = new NpgsqlCommand("INSERT INTO itdesk.migrations(version, checksum) VALUES (@v, @c); UPDATE itdesk.schema_info SET schema_version = @v WHERE id = 1", conn, tx);
            ins.Parameters.AddWithValue("v", m.Version);
            ins.Parameters.AddWithValue("c", m.Checksum);
            await ins.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Gesamtes Schema als SQL-Skript (für Datenbank-Administratoren, die es selbst einspielen wollen).</summary>
    internal static string RenderAll(string database)
    {
        var roles = RolesFor(database);
        var sb = new StringBuilder();
        foreach (var m in Migrations)
        {
            sb.Append("-- Migration ").Append(m.Version).Append('\n');
            sb.Append(Render(m.Template, database, roles).Trim()).Append('\n');
            sb.Append($"INSERT INTO itdesk.migrations(version, checksum) VALUES ({m.Version}, '{m.Checksum}');\n");
            sb.Append($"UPDATE itdesk.schema_info SET schema_version = {m.Version} WHERE id = 1;\n\n");
        }
        return sb.ToString();
    }

    public static string Ident(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    public static string Literal(string value) => "'" + value.Replace("'", "''") + "'";

    internal static async Task ExecAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        return (T)(await cmd.ExecuteScalarAsync(ct))!;
    }

    // ───────────────────────────── Migration 1 ─────────────────────────────
    // Achtung: nach Veröffentlichung nie mehr ändern (Prüfsumme) – Änderungen als Migration 2, 3 … anhängen.

    private const string Migration1 = """
        DO $roles$
        DECLARE r text;
        BEGIN
          FOREACH r IN ARRAY ARRAY[{{READONLY_LIT}}, {{USER_LIT}}, {{ADMIN_LIT}}] LOOP
            IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = r) THEN
              EXECUTE format('CREATE ROLE %I NOLOGIN', r);
            END IF;
          END LOOP;
        END
        $roles$;
        GRANT {{READONLY}} TO {{USER}};
        GRANT {{USER}} TO {{ADMIN}};

        REVOKE CONNECT, TEMPORARY ON DATABASE {{DB}} FROM PUBLIC;
        GRANT CONNECT ON DATABASE {{DB}} TO {{READONLY}};

        CREATE SCHEMA itdesk;
        REVOKE ALL ON SCHEMA itdesk FROM PUBLIC;
        GRANT USAGE ON SCHEMA itdesk TO {{READONLY}};

        CREATE TABLE itdesk.schema_info(
          id int PRIMARY KEY DEFAULT 1 CHECK (id = 1),
          schema_version int NOT NULL,
          min_client_schema int NOT NULL,
          min_app_version text NOT NULL,
          role_prefix text NOT NULL,
          created_at timestamptz NOT NULL DEFAULT now());
        INSERT INTO itdesk.schema_info(schema_version, min_client_schema, min_app_version, role_prefix)
          VALUES (0, 1, {{MIN_APP_VERSION}}, {{PREFIX_LIT}});

        CREATE TABLE itdesk.migrations(
          version int PRIMARY KEY,
          checksum text NOT NULL,
          applied_at timestamptz NOT NULL DEFAULT now(),
          applied_by text NOT NULL DEFAULT session_user);

        -- Team-Schlüssel: nur Generation und Prüfwert; der Schlüssel selbst liegt pro Benutzer verpackt in users.vault_key.
        CREATE TABLE itdesk.vault(
          id int PRIMARY KEY DEFAULT 1 CHECK (id = 1),
          key_generation int NOT NULL,
          check_blob bytea NOT NULL,
          updated_at timestamptz NOT NULL DEFAULT now(),
          updated_by text NOT NULL DEFAULT session_user);

        CREATE TABLE itdesk.users(
          login text PRIMARY KEY CHECK (login ~ '^[a-z][a-z0-9._-]{1,62}$'),
          display_name text,
          role text NOT NULL CHECK (role IN ('admin', 'user', 'readonly')),
          public_key bytea NOT NULL CHECK (length(public_key) = 32),
          private_key bytea NOT NULL,
          kdf_salt bytea NOT NULL,
          kdf_mem int NOT NULL,
          kdf_passes int NOT NULL,
          vault_key bytea NOT NULL,
          key_generation int NOT NULL,
          must_change_password boolean NOT NULL DEFAULT false,
          created_at timestamptz NOT NULL DEFAULT now(),
          created_by text NOT NULL DEFAULT session_user,
          updated_at timestamptz NOT NULL DEFAULT now());

        CREATE TABLE itdesk.folders(
          id uuid PRIMARY KEY,
          parent_id uuid,
          version bigint NOT NULL,
          updated_at timestamptz NOT NULL,
          deleted boolean NOT NULL DEFAULT false,
          data bytea NOT NULL);
        CREATE INDEX ix_folders_parent ON itdesk.folders(parent_id);

        CREATE TABLE itdesk.entries(
          id uuid PRIMARY KEY,
          folder_id uuid,
          version bigint NOT NULL,
          updated_at timestamptz NOT NULL,
          deleted boolean NOT NULL DEFAULT false,
          data bytea NOT NULL,
          secret bytea,
          otp bytea);
        CREATE INDEX ix_entries_folder ON itdesk.entries(folder_id);

        CREATE TABLE itdesk.objects(
          id uuid PRIMARY KEY,
          kind text NOT NULL,
          version bigint NOT NULL,
          updated_at timestamptz NOT NULL,
          deleted boolean NOT NULL DEFAULT false,
          data bytea NOT NULL,
          secret bytea);
        CREATE INDEX ix_objects_kind ON itdesk.objects(kind);

        CREATE TABLE itdesk.audit(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          at timestamptz NOT NULL DEFAULT now(),
          login text NOT NULL DEFAULT session_user,
          tbl text NOT NULL,
          item text NOT NULL,
          op text NOT NULL,
          version bigint);
        CREATE INDEX ix_audit_at ON itdesk.audit(at);

        -- Versionssperre: Clients melden beim Verbinden ihren Schema-Stand (Option itdesk.client_schema).
        -- Zu alte Programmversionen sehen und ändern dadurch nichts und können die Daten nicht beschädigen.
        CREATE FUNCTION itdesk.client_ok() RETURNS boolean
          LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
          SELECT CASE WHEN coalesce(current_setting('itdesk.client_schema', true), '') ~ '^[0-9]{1,6}$'
            THEN current_setting('itdesk.client_schema', true)::int >= (SELECT min_client_schema FROM itdesk.schema_info WHERE id = 1)
            ELSE false END
        $f$;

        CREATE FUNCTION itdesk.is_admin() RETURNS boolean
          LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
          SELECT pg_has_role(session_user, {{ADMIN_LIT}}, 'MEMBER')
        $f$;

        -- Protokoll und Änderungs-Benachrichtigung (LISTEN itdesk_changes) für alle Änderungen.
        CREATE FUNCTION itdesk.track_item() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF TG_OP = 'DELETE' THEN
            INSERT INTO itdesk.audit(tbl, item, op, version) VALUES (TG_TABLE_NAME, OLD.id::text, 'PURGE', OLD.version);
          ELSIF TG_OP = 'INSERT' THEN
            INSERT INTO itdesk.audit(tbl, item, op, version) VALUES (TG_TABLE_NAME, NEW.id::text, 'INSERT', NEW.version);
          ELSE
            INSERT INTO itdesk.audit(tbl, item, op, version) VALUES (TG_TABLE_NAME, NEW.id::text,
              CASE WHEN NEW.deleted AND NOT OLD.deleted THEN 'DELETE' ELSE 'UPDATE' END, NEW.version);
          END IF;
          PERFORM pg_notify('itdesk_changes', coalesce(current_setting('application_name', true), ''));
          RETURN NULL;
        END
        $f$;

        CREATE FUNCTION itdesk.track_user() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF TG_OP = 'DELETE' THEN
            INSERT INTO itdesk.audit(tbl, item, op) VALUES ('users', OLD.login, 'DELETE');
          ELSE
            INSERT INTO itdesk.audit(tbl, item, op) VALUES ('users', NEW.login, TG_OP);
          END IF;
          PERFORM pg_notify('itdesk_changes', coalesce(current_setting('application_name', true), ''));
          RETURN NULL;
        END
        $f$;

        CREATE TRIGGER trg_folders_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.folders FOR EACH ROW EXECUTE FUNCTION itdesk.track_item();
        CREATE TRIGGER trg_entries_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.entries FOR EACH ROW EXECUTE FUNCTION itdesk.track_item();
        CREATE TRIGGER trg_objects_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.objects FOR EACH ROW EXECUTE FUNCTION itdesk.track_item();
        CREATE TRIGGER trg_users_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.users FOR EACH ROW EXECUTE FUNCTION itdesk.track_user();

        -- ---- Benutzerverwaltung -------------------------------------------------------------
        -- Admins brauchen kein CREATEROLE: Anlegen/Ändern/Löschen von Logins läuft nur über diese geprüften Funktionen.
        -- Passwörter kommen ausschließlich als SCRAM-Hash an (nie im Klartext).

        CREATE FUNCTION itdesk.group_for(p_role text) RETURNS text
          LANGUAGE sql IMMUTABLE SET search_path = pg_catalog, pg_temp AS $f$
          SELECT CASE p_role WHEN 'admin' THEN {{ADMIN_LIT}} WHEN 'user' THEN {{USER_LIT}} WHEN 'readonly' THEN {{READONLY_LIT}} END
        $f$;

        CREATE FUNCTION itdesk.check_admin_target(p_login text) RETURNS void
          LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF NOT itdesk.is_admin() THEN
            RAISE EXCEPTION 'Nur Administratoren dürfen Benutzer verwalten.' USING ERRCODE = '42501';
          END IF;
          IF p_login IS NULL OR p_login !~ '^[a-z][a-z0-9._-]{1,62}$' THEN
            RAISE EXCEPTION 'Ungültiger Benutzername.' USING ERRCODE = '22023';
          END IF;
          IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = p_login AND (rolsuper OR rolreplication OR rolbypassrls OR rolcreaterole OR rolcreatedb)) THEN
            RAISE EXCEPTION 'Das Konto „%“ wird nicht von IT-Desk verwaltet.', p_login USING ERRCODE = '42501';
          END IF;
        END
        $f$;

        CREATE FUNCTION itdesk.check_verifier(p_verifier text) RETURNS void
          LANGUAGE plpgsql IMMUTABLE SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF p_verifier IS NULL OR p_verifier !~ '^SCRAM-SHA-256\$[0-9]{4,7}:[A-Za-z0-9+/=]{16,64}\$[A-Za-z0-9+/=]{40,64}:[A-Za-z0-9+/=]{40,64}$' THEN
            RAISE EXCEPTION 'Ungültiger Passwort-Hash.' USING ERRCODE = '22023';
          END IF;
        END
        $f$;

        CREATE FUNCTION itdesk.check_admins_left() RETURNS void
          LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF NOT EXISTS (SELECT 1 FROM itdesk.users WHERE role = 'admin') THEN
            RAISE EXCEPTION 'Es muss mindestens ein Administrator bleiben.' USING ERRCODE = '42501';
          END IF;
        END
        $f$;

        CREATE FUNCTION itdesk.admin_create_login(p_login text, p_verifier text, p_role text) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          PERFORM itdesk.check_admin_target(p_login);
          PERFORM itdesk.check_verifier(p_verifier);
          IF itdesk.group_for(p_role) IS NULL THEN
            RAISE EXCEPTION 'Ungültige Rolle.' USING ERRCODE = '22023';
          END IF;
          IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = p_login) THEN
            RAISE EXCEPTION 'Auf dem Server gibt es bereits ein Konto „%“.', p_login USING ERRCODE = '42710';
          END IF;
          IF NOT EXISTS (SELECT 1 FROM itdesk.users WHERE login = p_login AND role = p_role) THEN
            RAISE EXCEPTION 'Zuerst den Benutzereintrag anlegen.' USING ERRCODE = '22023';
          END IF;
          EXECUTE format('CREATE ROLE %I LOGIN PASSWORD %L', p_login, p_verifier);
          EXECUTE format('GRANT %I TO %I', itdesk.group_for(p_role), p_login);
        END
        $f$;

        CREATE FUNCTION itdesk.admin_set_role(p_login text, p_role text) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        DECLARE g text;
        BEGIN
          PERFORM itdesk.check_admin_target(p_login);
          IF itdesk.group_for(p_role) IS NULL THEN
            RAISE EXCEPTION 'Ungültige Rolle.' USING ERRCODE = '22023';
          END IF;
          UPDATE itdesk.users SET role = p_role, updated_at = now() WHERE login = p_login;
          IF NOT FOUND THEN
            RAISE EXCEPTION 'Unbekannter Benutzer „%“.', p_login USING ERRCODE = '22023';
          END IF;
          PERFORM itdesk.check_admins_left();
          FOREACH g IN ARRAY ARRAY[{{ADMIN_LIT}}, {{USER_LIT}}, {{READONLY_LIT}}] LOOP
            IF pg_has_role(p_login, g, 'MEMBER') AND EXISTS (
                SELECT 1 FROM pg_auth_members m JOIN pg_roles a ON a.oid = m.roleid JOIN pg_roles b ON b.oid = m.member
                WHERE a.rolname = g AND b.rolname = p_login) THEN
              EXECUTE format('REVOKE %I FROM %I', g, p_login);
            END IF;
          END LOOP;
          EXECUTE format('GRANT %I TO %I', itdesk.group_for(p_role), p_login);
        END
        $f$;

        CREATE FUNCTION itdesk.admin_set_password(p_login text, p_verifier text) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          PERFORM itdesk.check_admin_target(p_login);
          PERFORM itdesk.check_verifier(p_verifier);
          IF NOT EXISTS (SELECT 1 FROM itdesk.users WHERE login = p_login) THEN
            RAISE EXCEPTION 'Unbekannter Benutzer „%“.', p_login USING ERRCODE = '22023';
          END IF;
          EXECUTE format('ALTER ROLE %I PASSWORD %L', p_login, p_verifier);
        END
        $f$;

        CREATE FUNCTION itdesk.admin_drop_login(p_login text) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          PERFORM itdesk.check_admin_target(p_login);
          IF p_login = session_user THEN
            RAISE EXCEPTION 'Das eigene Konto kann nicht entfernt werden.' USING ERRCODE = '42501';
          END IF;
          DELETE FROM itdesk.users WHERE login = p_login;
          IF NOT FOUND THEN
            RAISE EXCEPTION 'Unbekannter Benutzer „%“.', p_login USING ERRCODE = '22023';
          END IF;
          PERFORM itdesk.check_admins_left();
          IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = p_login) THEN
            EXECUTE format('DROP ROLE %I', p_login);
          END IF;
        END
        $f$;

        -- ---- Rechte ------------------------------------------------------------------------

        REVOKE ALL ON ALL TABLES IN SCHEMA itdesk FROM PUBLIC;
        REVOKE ALL ON ALL FUNCTIONS IN SCHEMA itdesk FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION itdesk.client_ok(), itdesk.is_admin() TO {{READONLY}};
        GRANT EXECUTE ON FUNCTION itdesk.admin_create_login(text, text, text), itdesk.admin_set_role(text, text),
          itdesk.admin_set_password(text, text), itdesk.admin_drop_login(text) TO {{ADMIN}};

        GRANT SELECT ON itdesk.schema_info, itdesk.migrations, itdesk.vault, itdesk.users TO {{READONLY}};
        GRANT SELECT ON itdesk.folders, itdesk.entries, itdesk.objects TO {{READONLY}};
        GRANT UPDATE (private_key, kdf_salt, kdf_mem, kdf_passes, must_change_password, updated_at) ON itdesk.users TO {{READONLY}};
        GRANT INSERT, UPDATE ON itdesk.folders, itdesk.entries, itdesk.objects TO {{USER}};
        GRANT INSERT, UPDATE, DELETE ON itdesk.users, itdesk.vault TO {{ADMIN}};
        GRANT DELETE ON itdesk.folders, itdesk.entries, itdesk.objects TO {{ADMIN}};
        GRANT SELECT ON itdesk.audit TO {{ADMIN}};

        -- ---- Row-Level-Security ----------------------------------------------------------------

        ALTER TABLE itdesk.folders ENABLE ROW LEVEL SECURITY;
        ALTER TABLE itdesk.entries ENABLE ROW LEVEL SECURITY;
        ALTER TABLE itdesk.objects ENABLE ROW LEVEL SECURITY;
        ALTER TABLE itdesk.vault ENABLE ROW LEVEL SECURITY;
        ALTER TABLE itdesk.users ENABLE ROW LEVEL SECURITY;

        CREATE POLICY p_client ON itdesk.folders USING (itdesk.client_ok()) WITH CHECK (itdesk.client_ok());
        CREATE POLICY p_client ON itdesk.entries USING (itdesk.client_ok()) WITH CHECK (itdesk.client_ok());
        CREATE POLICY p_client ON itdesk.objects USING (itdesk.client_ok()) WITH CHECK (itdesk.client_ok());
        CREATE POLICY p_client ON itdesk.vault USING (itdesk.client_ok()) WITH CHECK (itdesk.client_ok());
        -- Benutzer sehen nur ihren eigenen Eintrag (verpackte Schlüssel anderer bleiben verborgen), Admins alle.
        CREATE POLICY p_self ON itdesk.users
          USING (itdesk.client_ok() AND (login = current_user OR itdesk.is_admin()))
          WITH CHECK (itdesk.client_ok() AND (login = current_user OR itdesk.is_admin()));
        """;

    // ───────────────────────────── Migration 2 ─────────────────────────────
    // Abgleich für den Offline-Cache: Jede Zeile trägt die Transaktions-ID ihrer letzten Änderung (xid8).
    // Clients merken sich pg_snapshot_xmin() ihres letzten Abrufs und holen danach alle Zeilen mit txid >= diesem Wert –
    // so gehen auch Änderungen aus Transaktionen nicht verloren, die beim Abruf noch liefen.

    private const string Migration2 = """
        CREATE FUNCTION itdesk.stamp_txid() RETURNS trigger
          LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          NEW.txid := pg_current_xact_id();
          RETURN NEW;
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.stamp_txid() FROM PUBLIC;

        ALTER TABLE itdesk.folders ADD COLUMN txid xid8 NOT NULL DEFAULT pg_current_xact_id();
        ALTER TABLE itdesk.entries ADD COLUMN txid xid8 NOT NULL DEFAULT pg_current_xact_id();
        ALTER TABLE itdesk.objects ADD COLUMN txid xid8 NOT NULL DEFAULT pg_current_xact_id();
        CREATE INDEX ix_folders_txid ON itdesk.folders(txid);
        CREATE INDEX ix_entries_txid ON itdesk.entries(txid);
        CREATE INDEX ix_objects_txid ON itdesk.objects(txid);
        CREATE TRIGGER trg_folders_txid BEFORE INSERT OR UPDATE ON itdesk.folders FOR EACH ROW EXECUTE FUNCTION itdesk.stamp_txid();
        CREATE TRIGGER trg_entries_txid BEFORE INSERT OR UPDATE ON itdesk.entries FOR EACH ROW EXECUTE FUNCTION itdesk.stamp_txid();
        CREATE TRIGGER trg_objects_txid BEFORE INSERT OR UPDATE ON itdesk.objects FOR EACH ROW EXECUTE FUNCTION itdesk.stamp_txid();
        """;

    // ───────────────────────────── Migration 3 ─────────────────────────────
    // Ordner-Berechtigungen (ACL). Ein eingeschränkter Ordner (acl_folders) ist samt allem darunter nur für die eingetragenen
    // Benutzer (acl_members) sichtbar, wahlweise nur lesend; Administratoren sehen immer alles. Ohne Eintrag gelten die Rollen.
    // Durchgesetzt per Row-Level-Security (zusätzliche, einschränkende Richtlinien). acl_state.stamp zählt jede Änderung, die die
    // Sichtbarkeit verschieben kann (ACL, Verschieben von Ordnern/Sitzungen) – Clients holen dann vollständig neu ab, damit
    // nicht mehr sichtbare Zeilen aus der lokalen Kopie verschwinden. Ältere Clients kennen das nicht und werden gesperrt.

    private const string Migration3 = """
        CREATE TABLE itdesk.acl_folders(
          folder_id uuid PRIMARY KEY,
          updated_at timestamptz NOT NULL DEFAULT now(),
          updated_by text NOT NULL DEFAULT session_user);

        CREATE TABLE itdesk.acl_members(
          folder_id uuid NOT NULL REFERENCES itdesk.acl_folders(folder_id) ON DELETE CASCADE,
          login text NOT NULL REFERENCES itdesk.users(login) ON DELETE CASCADE,
          can_edit boolean NOT NULL DEFAULT true,
          PRIMARY KEY (folder_id, login));
        CREATE INDEX ix_acl_members_login ON itdesk.acl_members(login);

        CREATE TABLE itdesk.acl_state(
          id int PRIMARY KEY DEFAULT 1 CHECK (id = 1),
          stamp bigint NOT NULL);
        INSERT INTO itdesk.acl_state(stamp) VALUES (1);

        -- Ordner (samt Unterordnern), die der angemeldete Benutzer nicht sehen (p_write = false) bzw. nicht ändern
        -- (p_write = true) darf. Läuft als Eigentümer, sieht also den ganzen Baum. Für Administratoren leer.
        CREATE FUNCTION itdesk.acl_denied(p_write boolean) RETURNS SETOF uuid
          LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
          WITH RECURSIVE d(id) AS (
            SELECT a.folder_id FROM itdesk.acl_folders a
            WHERE NOT itdesk.is_admin() AND NOT EXISTS (
              SELECT 1 FROM itdesk.acl_members m
              WHERE m.folder_id = a.folder_id AND m.login = session_user AND (m.can_edit OR NOT p_write))
            UNION
            SELECT f.id FROM itdesk.folders f JOIN d ON f.parent_id = d.id)
          SELECT id FROM d
        $f$;

        -- Ordner löschen nur, wenn darunter nichts liegt, was der Benutzer nicht ändern darf (sonst bliebe es verwaist zurück).
        CREATE FUNCTION itdesk.acl_delete_ok(p_id uuid) RETURNS boolean
          LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
          SELECT itdesk.is_admin() OR NOT EXISTS (SELECT 1 FROM itdesk.acl_folders LIMIT 1) OR NOT EXISTS (
            WITH RECURSIVE sub(id) AS (
              SELECT p_id UNION SELECT f.id FROM itdesk.folders f JOIN sub ON f.parent_id = sub.id)
            SELECT 1 FROM sub JOIN itdesk.folders f ON f.id = sub.id
            WHERE NOT f.deleted AND sub.id <> p_id AND sub.id IN (SELECT itdesk.acl_denied(true)))
        $f$;

        CREATE FUNCTION itdesk.bump_acl() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF TG_TABLE_NAME IN ('acl_folders', 'acl_members') OR EXISTS (SELECT 1 FROM itdesk.acl_folders LIMIT 1) THEN
            UPDATE itdesk.acl_state SET stamp = stamp + 1 WHERE id = 1;
            PERFORM pg_notify('itdesk_changes', '');
          END IF;
          RETURN NULL;
        END
        $f$;

        CREATE FUNCTION itdesk.track_acl() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF TG_OP = 'DELETE' THEN
            INSERT INTO itdesk.audit(tbl, item, op)
              VALUES (TG_TABLE_NAME, OLD.folder_id::text || coalesce(' ' || (to_jsonb(OLD) ->> 'login'), ''), 'DELETE');
          ELSE
            INSERT INTO itdesk.audit(tbl, item, op)
              VALUES (TG_TABLE_NAME, NEW.folder_id::text || coalesce(' ' || (to_jsonb(NEW) ->> 'login'), ''), TG_OP);
          END IF;
          RETURN NULL;
        END
        $f$;

        REVOKE ALL ON FUNCTION itdesk.acl_denied(boolean), itdesk.acl_delete_ok(uuid), itdesk.bump_acl(), itdesk.track_acl() FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION itdesk.acl_denied(boolean), itdesk.acl_delete_ok(uuid) TO {{READONLY}};

        CREATE TRIGGER trg_acl_folders_bump AFTER INSERT OR UPDATE OR DELETE ON itdesk.acl_folders FOR EACH STATEMENT EXECUTE FUNCTION itdesk.bump_acl();
        CREATE TRIGGER trg_acl_members_bump AFTER INSERT OR UPDATE OR DELETE ON itdesk.acl_members FOR EACH STATEMENT EXECUTE FUNCTION itdesk.bump_acl();
        CREATE TRIGGER trg_acl_folders_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.acl_folders FOR EACH ROW EXECUTE FUNCTION itdesk.track_acl();
        CREATE TRIGGER trg_acl_members_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.acl_members FOR EACH ROW EXECUTE FUNCTION itdesk.track_acl();
        CREATE TRIGGER trg_folders_move AFTER UPDATE OF parent_id ON itdesk.folders FOR EACH ROW
          WHEN (OLD.parent_id IS DISTINCT FROM NEW.parent_id) EXECUTE FUNCTION itdesk.bump_acl();
        CREATE TRIGGER trg_entries_move AFTER UPDATE OF folder_id ON itdesk.entries FOR EACH ROW
          WHEN (OLD.folder_id IS DISTINCT FROM NEW.folder_id) EXECUTE FUNCTION itdesk.bump_acl();

        GRANT SELECT ON itdesk.acl_state TO {{READONLY}};
        GRANT SELECT, INSERT, UPDATE, DELETE ON itdesk.acl_folders, itdesk.acl_members TO {{ADMIN}};

        -- Einschränkende Richtlinien (werden mit p_client UND-verknüpft).
        CREATE POLICY p_acl_select ON itdesk.folders AS RESTRICTIVE FOR SELECT
          USING (id NOT IN (SELECT itdesk.acl_denied(false)));
        CREATE POLICY p_acl_insert ON itdesk.folders AS RESTRICTIVE FOR INSERT
          WITH CHECK (parent_id IS NULL OR parent_id NOT IN (SELECT itdesk.acl_denied(true)));
        CREATE POLICY p_acl_update ON itdesk.folders AS RESTRICTIVE FOR UPDATE
          USING (id NOT IN (SELECT itdesk.acl_denied(true)))
          WITH CHECK ((parent_id IS NULL OR parent_id NOT IN (SELECT itdesk.acl_denied(true))) AND (NOT deleted OR itdesk.acl_delete_ok(id)));
        CREATE POLICY p_acl_delete ON itdesk.folders AS RESTRICTIVE FOR DELETE
          USING (id NOT IN (SELECT itdesk.acl_denied(true)));

        CREATE POLICY p_acl_select ON itdesk.entries AS RESTRICTIVE FOR SELECT
          USING (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(false)));
        CREATE POLICY p_acl_insert ON itdesk.entries AS RESTRICTIVE FOR INSERT
          WITH CHECK (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)));
        CREATE POLICY p_acl_update ON itdesk.entries AS RESTRICTIVE FOR UPDATE
          USING (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)))
          WITH CHECK (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)));
        CREATE POLICY p_acl_delete ON itdesk.entries AS RESTRICTIVE FOR DELETE
          USING (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)));

        -- Clients vor Schema-Stand 3 kennen die Berechtigungen nicht (lokale Kopie würde verborgene Ordner behalten).
        UPDATE itdesk.schema_info SET min_client_schema = 3 WHERE id = 1;
        """;

    // ───────────────────────────── Migration 4 ─────────────────────────────
    // Manipulationssicheres Protokoll: Jede Zeile bekommt eine laufende Nummer (seq) und einen SHA-256-Wert über die
    // vorherige Zeile und den eigenen Inhalt (Hash-Kette). Wer eine Zeile nachträglich ändert oder löscht, bricht die Kette;
    // IT-Desk prüft sie beim Anzeigen (AuditChain). Aufbau des Inhalts: siehe AuditChain.Canonical – muss exakt übereinstimmen.
    // Die Sperre serialisiert das Anhängen, damit die Kette auch bei gleichzeitigen Änderungen eindeutig bleibt.

    private const string Migration4 = """
        ALTER TABLE itdesk.audit ADD COLUMN seq bigint, ADD COLUMN hash bytea;

        CREATE FUNCTION itdesk.audit_canon(p_seq bigint, p_at timestamptz, p_login text, p_tbl text, p_item text, p_op text, p_version bigint)
          RETURNS bytea LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp AS $f$
          SELECT convert_to('itdesk-audit-v1' || E'\n' || p_seq::text
            || E'\n' || ((extract(epoch FROM p_at) * 1000000)::bigint)::text
            || E'\n' || octet_length(convert_to(p_login, 'UTF8'))::text || ':' || p_login
            || E'\n' || octet_length(convert_to(p_tbl, 'UTF8'))::text || ':' || p_tbl
            || E'\n' || octet_length(convert_to(p_item, 'UTF8'))::text || ':' || p_item
            || E'\n' || octet_length(convert_to(p_op, 'UTF8'))::text || ':' || p_op
            || E'\n' || coalesce(p_version::text, ''), 'UTF8')
        $f$;

        CREATE FUNCTION itdesk.audit_chain() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        DECLARE
          prev_seq bigint;
          prev_hash bytea;
        BEGIN
          PERFORM pg_advisory_xact_lock({{AUDIT_LOCK}});
          SELECT seq, hash INTO prev_seq, prev_hash FROM itdesk.audit WHERE seq IS NOT NULL ORDER BY seq DESC LIMIT 1;
          NEW.seq := coalesce(prev_seq, 0) + 1;
          NEW.hash := sha256(coalesce(prev_hash, decode(repeat('00', 32), 'hex'))
            || itdesk.audit_canon(NEW.seq, NEW.at, NEW.login, NEW.tbl, NEW.item, NEW.op, NEW.version));
          RETURN NEW;
        END
        $f$;

        -- Bestehende Zeilen in der Reihenfolge ihrer Entstehung verketten.
        LOCK TABLE itdesk.audit IN EXCLUSIVE MODE;
        DO $f$
        DECLARE
          r record;
          n bigint := 0;
          h bytea := decode(repeat('00', 32), 'hex');
        BEGIN
          FOR r IN SELECT id, at, login, tbl, item, op, version FROM itdesk.audit ORDER BY id LOOP
            n := n + 1;
            h := sha256(h || itdesk.audit_canon(n, r.at, r.login, r.tbl, r.item, r.op, r.version));
            UPDATE itdesk.audit SET seq = n, hash = h WHERE id = r.id;
          END LOOP;
        END
        $f$;

        CREATE UNIQUE INDEX ux_audit_seq ON itdesk.audit(seq);
        CREATE TRIGGER trg_audit_chain BEFORE INSERT ON itdesk.audit FOR EACH ROW EXECUTE FUNCTION itdesk.audit_chain();
        REVOKE ALL ON FUNCTION itdesk.audit_canon(bigint, timestamptz, text, text, text, text, bigint), itdesk.audit_chain() FROM PUBLIC;
        """;

    // ───────────────────────────── Migration 5 ─────────────────────────────
    // Schutz vor untergeschobenen Schlüsseln (ersetzt die unveröffentlichte erste Fassung dieser Migration):
    // - admin_log: signiertes, nur anhängendes Log der Administratoren (siehe AdminLog).
    // - key_chain: jede Generation des Team-Schlüssels von einem Administrator aus dem Log unterschrieben (siehe KeyChain).
    // - users: persönlicher Signaturschlüssel (vom Benutzer selbst erzeugt) und Bestätigung des öffentlichen Schlüssels
    //   durch einen Administrator (key_proof, key_proof_by).
    // Dazu Schlüssel der SSH-Bibliothek (objects) optional einem Ordner zuordnen: Sie unterliegen dann dessen Berechtigungen.

    private const string Migration5 = """
        CREATE TABLE itdesk.admin_log(
          seq int PRIMARY KEY CHECK (seq >= 1),
          action text NOT NULL CHECK (action IN ('add', 'remove')),
          login text NOT NULL,
          signing_key bytea CHECK (length(signing_key) = 32),
          prev_hash bytea NOT NULL CHECK (length(prev_hash) = 32),
          signer text NOT NULL,
          signature bytea NOT NULL CHECK (length(signature) = 64),
          created_at timestamptz NOT NULL DEFAULT now(),
          created_by text NOT NULL DEFAULT session_user,
          CHECK ((action = 'add') = (signing_key IS NOT NULL)));
        CREATE TABLE itdesk.key_chain(
          generation int PRIMARY KEY,
          commitment bytea NOT NULL CHECK (length(commitment) = 32),
          admin_seq int NOT NULL,
          signer text NOT NULL,
          signature bytea NOT NULL CHECK (length(signature) = 64),
          created_at timestamptz NOT NULL DEFAULT now(),
          created_by text NOT NULL DEFAULT session_user);
        ALTER TABLE itdesk.admin_log ENABLE ROW LEVEL SECURITY;
        ALTER TABLE itdesk.key_chain ENABLE ROW LEVEL SECURITY;
        CREATE POLICY p_client ON itdesk.admin_log USING (itdesk.client_ok()) WITH CHECK (itdesk.client_ok());
        CREATE POLICY p_client ON itdesk.key_chain USING (itdesk.client_ok()) WITH CHECK (itdesk.client_ok());
        GRANT SELECT ON itdesk.admin_log, itdesk.key_chain TO {{READONLY}};
        GRANT INSERT ON itdesk.admin_log, itdesk.key_chain TO {{ADMIN}};

        ALTER TABLE itdesk.users
          ADD COLUMN signing_key bytea CHECK (length(signing_key) = 32),
          ADD COLUMN signing_private bytea,
          ADD COLUMN key_proof bytea,
          ADD COLUMN key_proof_by text;
        GRANT UPDATE (signing_key, signing_private) ON itdesk.users TO {{READONLY}};

        -- Den eigenen Signaturschlüssel setzt ein Benutzer nur einmal; ändern oder löschen dürfen ihn nur Administratoren
        -- (Passwort zurücksetzen). Schützt vor Versehen; gegen den Datenbankbetreiber hilft der Fingerabdruck-Vergleich.
        CREATE FUNCTION itdesk.users_signing_guard() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          IF OLD.signing_key IS NOT NULL AND NEW.signing_key IS DISTINCT FROM OLD.signing_key AND NOT itdesk.is_admin() THEN
            RAISE EXCEPTION 'Der Signaturschlüssel kann nur von einem Administrator geändert werden.' USING ERRCODE = '42501';
          END IF;
          RETURN NEW;
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.users_signing_guard() FROM PUBLIC;
        CREATE TRIGGER trg_users_signing BEFORE UPDATE OF signing_key ON itdesk.users FOR EACH ROW EXECUTE FUNCTION itdesk.users_signing_guard();

        ALTER TABLE itdesk.objects ADD COLUMN folder_id uuid;
        CREATE INDEX ix_objects_folder ON itdesk.objects(folder_id);
        CREATE POLICY p_acl_select ON itdesk.objects AS RESTRICTIVE FOR SELECT
          USING (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(false)));
        CREATE POLICY p_acl_insert ON itdesk.objects AS RESTRICTIVE FOR INSERT
          WITH CHECK (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)));
        CREATE POLICY p_acl_update ON itdesk.objects AS RESTRICTIVE FOR UPDATE
          USING (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)))
          WITH CHECK (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)));
        CREATE POLICY p_acl_delete ON itdesk.objects AS RESTRICTIVE FOR DELETE
          USING (folder_id IS NULL OR folder_id NOT IN (SELECT itdesk.acl_denied(true)));
        CREATE TRIGGER trg_objects_move AFTER UPDATE OF folder_id ON itdesk.objects FOR EACH ROW
          WHEN (OLD.folder_id IS DISTINCT FROM NEW.folder_id) EXECUTE FUNCTION itdesk.bump_acl();

        -- Ältere Clients prüfen die Schlüsselkette nicht und kennen die Ordnerbindung nicht.
        UPDATE itdesk.schema_info SET min_client_schema = 4 WHERE id = 1;
        """;

    // ───────────────────────────── Migration 6 ─────────────────────────────
    // Quantensichere Hybridverfahren (TeamCrypto, HybridSignature):
    // - users: ML-KEM-768-Schlüssel (kem_key, verpackt kem_private) und Bestätigung des Benutzers über den Team-Schlüssel
    //   (kem_attest); Signaturschlüssel klassisch (32 Byte) oder hybrid Ed25519 + ML-DSA-65 (1985 Byte).
    // - admin_log: hybride Schlüssel und Signaturen (3374 Byte), Aktion 'rekey' (Wechsel klassisch → hybrid).
    // - key_chain: hybride Signaturen und mit unterschriebene Merkmale (flags, z. B. „nur noch hybrid verpackt“).
    // Ältere Clients kennen die Formate nicht und würden etwa klassisch neu verpacken: Sie sehen ab jetzt nur ihre lokale Kopie.

    private const string Migration6 = """
        ALTER TABLE itdesk.admin_log
          DROP CONSTRAINT admin_log_action_check,
          DROP CONSTRAINT admin_log_signing_key_check,
          DROP CONSTRAINT admin_log_signature_check,
          DROP CONSTRAINT admin_log_check;
        ALTER TABLE itdesk.admin_log
          ADD CONSTRAINT admin_log_action_check CHECK (action IN ('add', 'remove', 'rekey')),
          ADD CONSTRAINT admin_log_signing_key_check CHECK (length(signing_key) IN (32, 1985)),
          ADD CONSTRAINT admin_log_signature_check CHECK (length(signature) IN (64, 3374)),
          ADD CONSTRAINT admin_log_check CHECK ((action IN ('add', 'rekey')) = (signing_key IS NOT NULL));

        ALTER TABLE itdesk.key_chain DROP CONSTRAINT key_chain_signature_check;
        ALTER TABLE itdesk.key_chain
          ADD CONSTRAINT key_chain_signature_check CHECK (length(signature) IN (64, 3374)),
          ADD COLUMN flags int NOT NULL DEFAULT 0;

        ALTER TABLE itdesk.users DROP CONSTRAINT users_signing_key_check;
        ALTER TABLE itdesk.users
          ADD CONSTRAINT users_signing_key_check CHECK (length(signing_key) IN (32, 1985)),
          ADD COLUMN kem_key bytea CHECK (length(kem_key) = 1184),
          ADD COLUMN kem_private bytea,
          ADD COLUMN kem_attest bytea;
        GRANT UPDATE (kem_key, kem_private, kem_attest) ON itdesk.users TO {{READONLY}};

        -- Signatur- und ML-KEM-Schlüssel setzt ein Benutzer nur einmal; ändern dürfen ihn nur Administratoren (Passwort
        -- zurücksetzen). Einzige Ausnahme: der Wechsel vom klassischen auf den hybriden Signaturschlüssel mit gleichem Ed25519-Teil.
        DROP TRIGGER trg_users_signing ON itdesk.users;
        CREATE OR REPLACE FUNCTION itdesk.users_signing_guard() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          IF NOT itdesk.is_admin() THEN
            IF OLD.signing_key IS NOT NULL AND NEW.signing_key IS DISTINCT FROM OLD.signing_key
               AND NOT (length(OLD.signing_key) = 32 AND length(NEW.signing_key) = 1985 AND get_byte(NEW.signing_key, 0) = 2
                        AND substring(NEW.signing_key from 2 for 32) = OLD.signing_key) THEN
              RAISE EXCEPTION 'Der Signaturschlüssel kann nur von einem Administrator geändert werden.' USING ERRCODE = '42501';
            END IF;
            IF OLD.kem_key IS NOT NULL AND NEW.kem_key IS DISTINCT FROM OLD.kem_key THEN
              RAISE EXCEPTION 'Der ML-KEM-Schlüssel kann nur von einem Administrator geändert werden.' USING ERRCODE = '42501';
            END IF;
          END IF;
          RETURN NEW;
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.users_signing_guard() FROM PUBLIC;
        CREATE TRIGGER trg_users_signing BEFORE UPDATE OF signing_key, kem_key ON itdesk.users FOR EACH ROW EXECUTE FUNCTION itdesk.users_signing_guard();

        UPDATE itdesk.schema_info SET min_client_schema = 6 WHERE id = 1;
        """;

    // ───────────────────────────── Migration 7 ─────────────────────────────
    // Verbindungsprotokoll: Wer hat wann eine Sitzung geöffnet (tbl 'connections', op 'CONNECT'). Die Zeile landet in der
    // Hash-Kette des Protokolls. Als Konto gilt immer der angemeldete Benutzer (session_user) – fremde Namen lassen sich nicht
    // eintragen. Ältere Clients protokollieren nur nicht; min_client_schema bleibt deshalb unverändert.

    private const string Migration7 = """
        CREATE FUNCTION itdesk.log_connect(p_item uuid) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF NOT itdesk.client_ok() THEN
            RAISE EXCEPTION 'Diese IT-Desk-Version ist zu alt für die Datenbank.' USING ERRCODE = '42501';
          END IF;
          IF EXISTS (SELECT 1 FROM itdesk.entries WHERE id = p_item AND NOT deleted) THEN
            INSERT INTO itdesk.audit(tbl, item, op) VALUES ('connections', p_item::text, 'CONNECT');
          END IF;
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.log_connect(uuid) FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION itdesk.log_connect(uuid) TO {{READONLY}};
        """;

    // ───────────────────────────── Migration 8 ─────────────────────────────
    // Gruppen für Ordnerberechtigungen: Ein eingeschränkter Ordner lässt sich zusätzlich zu einzelnen Benutzern (acl_members)
    // ganzen Gruppen freigeben (acl_groups). Der Gruppenname ist mit dem Team-Schlüssel verschlüsselt (der Server kennt nur
    // die ID und die Mitglieder). acl_denied berücksichtigt beide Wege. Ältere Clients sehen weiter nur ihre Rechte, ein älterer
    // Admin-Client lässt Gruppenfreigaben beim Speichern unangetastet; min_client_schema bleibt deshalb unverändert.

    private const string Migration8 = """
        CREATE TABLE itdesk.groups(
          id uuid PRIMARY KEY,
          name bytea NOT NULL,
          updated_at timestamptz NOT NULL DEFAULT now(),
          updated_by text NOT NULL DEFAULT session_user);

        CREATE TABLE itdesk.group_members(
          group_id uuid NOT NULL REFERENCES itdesk.groups(id) ON DELETE CASCADE,
          login text NOT NULL REFERENCES itdesk.users(login) ON DELETE CASCADE,
          PRIMARY KEY (group_id, login));
        CREATE INDEX ix_group_members_login ON itdesk.group_members(login);

        CREATE TABLE itdesk.acl_groups(
          folder_id uuid NOT NULL REFERENCES itdesk.acl_folders(folder_id) ON DELETE CASCADE,
          group_id uuid NOT NULL REFERENCES itdesk.groups(id) ON DELETE CASCADE,
          can_edit boolean NOT NULL DEFAULT true,
          PRIMARY KEY (folder_id, group_id));
        CREATE INDEX ix_acl_groups_group ON itdesk.acl_groups(group_id);

        CREATE OR REPLACE FUNCTION itdesk.acl_denied(p_write boolean) RETURNS SETOF uuid
          LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
          WITH RECURSIVE d(id) AS (
            SELECT a.folder_id FROM itdesk.acl_folders a
            WHERE NOT itdesk.is_admin()
              AND NOT EXISTS (
                SELECT 1 FROM itdesk.acl_members m
                WHERE m.folder_id = a.folder_id AND m.login = session_user AND (m.can_edit OR NOT p_write))
              AND NOT EXISTS (
                SELECT 1 FROM itdesk.acl_groups g JOIN itdesk.group_members gm ON gm.group_id = g.group_id
                WHERE g.folder_id = a.folder_id AND gm.login = session_user AND (g.can_edit OR NOT p_write))
            UNION
            SELECT f.id FROM itdesk.folders f JOIN d ON f.parent_id = d.id)
          SELECT id FROM d
        $f$;

        CREATE FUNCTION itdesk.track_group() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        DECLARE r jsonb;
        BEGIN
          IF TG_OP = 'DELETE' THEN r := to_jsonb(OLD); ELSE r := to_jsonb(NEW); END IF;
          INSERT INTO itdesk.audit(tbl, item, op) VALUES (TG_TABLE_NAME,
            CASE TG_TABLE_NAME
              WHEN 'groups' THEN r ->> 'id'
              WHEN 'group_members' THEN (r ->> 'group_id') || ' ' || (r ->> 'login')
              ELSE (r ->> 'folder_id') || ' ' || (r ->> 'group_id')
            END, TG_OP);
          RETURN NULL;
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.track_group() FROM PUBLIC;

        CREATE TRIGGER trg_group_members_bump AFTER INSERT OR UPDATE OR DELETE ON itdesk.group_members FOR EACH STATEMENT EXECUTE FUNCTION itdesk.bump_acl();
        CREATE TRIGGER trg_acl_groups_bump AFTER INSERT OR UPDATE OR DELETE ON itdesk.acl_groups FOR EACH STATEMENT EXECUTE FUNCTION itdesk.bump_acl();
        CREATE TRIGGER trg_groups_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.groups FOR EACH ROW EXECUTE FUNCTION itdesk.track_group();
        CREATE TRIGGER trg_group_members_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.group_members FOR EACH ROW EXECUTE FUNCTION itdesk.track_group();
        CREATE TRIGGER trg_acl_groups_audit AFTER INSERT OR UPDATE OR DELETE ON itdesk.acl_groups FOR EACH ROW EXECUTE FUNCTION itdesk.track_group();

        GRANT SELECT, INSERT, UPDATE, DELETE ON itdesk.groups, itdesk.group_members, itdesk.acl_groups TO {{ADMIN}};
        """;

    // ───────────────────────────── Migration 9 ─────────────────────────────
    // Richtlinien und Sicherungsprotokoll:
    // - policy.max_offline_days: Wie lange eine lokale Kopie ohne Verbindung geöffnet werden darf (NULL = unbegrenzt). Jeder
    //   Client merkt sich den Wert beim Abgleich; danach löscht er die Kopie statt sie zu öffnen. Ändern nur über
    //   set_offline_policy (Administratoren), die Änderung landet im Protokoll.
    // - log_backup: Jede manuelle Sicherung oder jedes Einspielen wird protokolliert (tbl 'backups'); nur Administratoren
    //   dürfen es, und andere Administratoren werden darauf hingewiesen.
    // Ältere Clients kennen beides nicht und arbeiten unverändert weiter; min_client_schema bleibt deshalb gleich.

    private const string Migration9 = """
        CREATE TABLE itdesk.policy(
          id int PRIMARY KEY CHECK (id = 1),
          max_offline_days int NULL CHECK (max_offline_days IS NULL OR max_offline_days BETWEEN 1 AND 3650),
          updated_at timestamptz NOT NULL DEFAULT now(),
          updated_by text NOT NULL DEFAULT session_user);
        INSERT INTO itdesk.policy(id) VALUES (1);
        REVOKE ALL ON itdesk.policy FROM PUBLIC;
        GRANT SELECT ON itdesk.policy TO {{READONLY}};

        CREATE FUNCTION itdesk.set_offline_policy(p_days int) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF NOT itdesk.client_ok() THEN
            RAISE EXCEPTION 'Diese IT-Desk-Version ist zu alt für die Datenbank.' USING ERRCODE = '42501';
          END IF;
          IF NOT itdesk.is_admin() THEN
            RAISE EXCEPTION 'Nur Administratoren dürfen Richtlinien ändern.' USING ERRCODE = '42501';
          END IF;
          UPDATE itdesk.policy SET max_offline_days = p_days, updated_at = now(), updated_by = session_user WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op) VALUES ('policy', 'max_offline_days=' || COALESCE(p_days::text, 'unbegrenzt'), 'UPDATE');
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.set_offline_policy(int) FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION itdesk.set_offline_policy(int) TO {{ADMIN}};

        CREATE FUNCTION itdesk.log_backup(p_kind text) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF NOT itdesk.client_ok() THEN
            RAISE EXCEPTION 'Diese IT-Desk-Version ist zu alt für die Datenbank.' USING ERRCODE = '42501';
          END IF;
          IF NOT itdesk.is_admin() THEN
            RAISE EXCEPTION 'Nur Administratoren dürfen Sicherungen ziehen oder einspielen.' USING ERRCODE = '42501';
          END IF;
          IF p_kind NOT IN ('backup', 'restore') THEN
            RAISE EXCEPTION 'Unbekannte Art der Sicherung.' USING ERRCODE = '22023';
          END IF;
          INSERT INTO itdesk.audit(tbl, item, op) VALUES ('backups', p_kind, 'BACKUP');
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.log_backup(text) FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION itdesk.log_backup(text) TO {{ADMIN}};
        """;

    // ───────────────────────────── Migration 11 ─────────────────────────────
    // Ausgang einer Sicherung oder eines Einspielens: log_backup steht davor im Protokoll, log_backup_result danach
    // (tbl 'backup_results', item z. B. 'restore-failed'). Eigene Tabelle im Protokoll, damit ältere Clients – die jede
    // Zeile mit tbl 'backups' als neue Sicherung melden – keine doppelten Hinweise zeigen. min_client_schema bleibt gleich.

    private const string Migration11 = """
        CREATE FUNCTION itdesk.log_backup_result(p_kind text, p_ok boolean) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF NOT itdesk.client_ok() THEN
            RAISE EXCEPTION 'Diese IT-Desk-Version ist zu alt für die Datenbank.' USING ERRCODE = '42501';
          END IF;
          IF NOT itdesk.is_admin() THEN
            RAISE EXCEPTION 'Nur Administratoren dürfen Sicherungen ziehen oder einspielen.' USING ERRCODE = '42501';
          END IF;
          IF p_kind NOT IN ('backup', 'restore') OR p_ok IS NULL THEN
            RAISE EXCEPTION 'Unbekannte Art der Sicherung.' USING ERRCODE = '22023';
          END IF;
          INSERT INTO itdesk.audit(tbl, item, op)
          VALUES ('backup_results', p_kind || CASE WHEN p_ok THEN '-ok' ELSE '-failed' END, 'BACKUP');
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.log_backup_result(text, boolean) FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION itdesk.log_backup_result(text, boolean) TO {{ADMIN}};
        """;

    // ───────────────────────────── Migration 10 ─────────────────────────────
    // Status des Backup-Dienstes (tools/backup-service): Der Dienst schreibt nach jedem Lauf mit seinem Einrichtungskonto
    // eine Zeile (Zeitpunkt, Name des Auftrags, Erfolg, kurze Meldung, nächster geplanter Lauf). Jeder Client liest die
    // neueste beim Abgleich und meldet Fehlschläge oder einen überfälligen Lauf allen Benutzern. Nur Betriebsdaten, keine
    // Inhalte. Ältere Clients ignorieren die Tabelle; min_client_schema bleibt gleich.

    private const string Migration10 = """
        CREATE TABLE itdesk.backup_status(
          id bigserial PRIMARY KEY,
          at timestamptz NOT NULL,
          job text NOT NULL CHECK (length(job) BETWEEN 1 AND 200),
          ok boolean NOT NULL,
          message text NOT NULL CHECK (length(message) <= 2000),
          next_due timestamptz NULL);
        REVOKE ALL ON itdesk.backup_status FROM PUBLIC;
        GRANT SELECT ON itdesk.backup_status TO {{READONLY}};
        """;

    // ───────────────────────────── Migration 12 ─────────────────────────────
    // Zero-Knowledge auch für den Backup-Dienst: Statt Auftragsname und Fehlertext (mit Hosts und Pfaden) nur die zufällige
    // Auftrags-ID und eine feste Fehlerart. Vorhandene Zeilen mit Klartext werden gelöscht. Ältere Clients lesen die Tabelle
    // nicht mehr erfolgreich und melden dann nur nichts; min_client_schema bleibt gleich.
    // Dazu Richtlinie policy.allow_password_manager: Ob Benutzer Zugangsdaten dieser Team-Datenbank in ihren privaten
    // Passwortmanager (Bitwarden) übertragen dürfen. Standard: nein. Ändern nur über set_password_manager_policy.

    private const string Migration12 = """
        DELETE FROM itdesk.backup_status;
        ALTER TABLE itdesk.backup_status DROP COLUMN message;
        ALTER TABLE itdesk.backup_status ADD COLUMN problem text NOT NULL DEFAULT ''
          CHECK (problem IN ('', 'dump', 'targets', 'other'));
        ALTER TABLE itdesk.backup_status ADD COLUMN failed_targets int NOT NULL DEFAULT 0 CHECK (failed_targets BETWEEN 0 AND 100);
        ALTER TABLE itdesk.backup_status ADD CONSTRAINT backup_status_job_id CHECK (job ~ '^[a-z0-9]{1,40}$');

        ALTER TABLE itdesk.policy ADD COLUMN allow_password_manager boolean NOT NULL DEFAULT false;
        CREATE FUNCTION itdesk.set_password_manager_policy(p_allow boolean) RETURNS void
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
        BEGIN
          IF NOT itdesk.client_ok() THEN
            RAISE EXCEPTION 'Diese IT-Desk-Version ist zu alt für die Datenbank.' USING ERRCODE = '42501';
          END IF;
          IF NOT itdesk.is_admin() THEN
            RAISE EXCEPTION 'Nur Administratoren dürfen Richtlinien ändern.' USING ERRCODE = '42501';
          END IF;
          UPDATE itdesk.policy SET allow_password_manager = p_allow, updated_at = now(), updated_by = session_user WHERE id = 1;
          INSERT INTO itdesk.audit(tbl, item, op) VALUES ('policy', 'allow_password_manager=' || CASE WHEN p_allow THEN '1' ELSE '0' END, 'UPDATE');
        END
        $f$;
        REVOKE ALL ON FUNCTION itdesk.set_password_manager_policy(boolean) FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION itdesk.set_password_manager_policy(boolean) TO {{ADMIN}};
        """;
}
