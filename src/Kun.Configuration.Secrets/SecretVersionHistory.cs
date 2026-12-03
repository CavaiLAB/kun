namespace Kun.Configuration.Secrets;

// 在线角色只读版本水位。两个触发器与密文在同一事务推进它；删除所有值也保留最后使用过的版本。
internal static class SecretVersionHistory
{
    internal const string Heads = SecretStoreStorage.Schema + ".secret_heads";

    internal static string Migration(string guard, string tenantRole, string platformRole) => $$"""
        ALTER TABLE plugin_qian_config_secrets.secret_versions ADD COLUMN IF NOT EXISTS previous_until timestamptz;
        ALTER TABLE plugin_qian_config_secrets.secret_versions ADD COLUMN IF NOT EXISTS envelope_format smallint NOT NULL DEFAULT 1;
        ALTER TABLE plugin_qian_config_secrets.secret_versions DROP CONSTRAINT IF EXISTS secret_versions_state_check;
        ALTER TABLE plugin_qian_config_secrets.secret_versions ADD CONSTRAINT secret_versions_state_check
          CHECK (state IN ('pending', 'current', 'previous'));
        CREATE TABLE IF NOT EXISTS plugin_qian_config_secrets.secret_heads (
          tenant_id text, scope text NOT NULL, path text NOT NULL, version bigint NOT NULL CHECK (version >= 0),
          current_id uuid, UNIQUE NULLS NOT DISTINCT (tenant_id, scope, path));
        INSERT INTO plugin_qian_config_secrets.secret_heads(tenant_id, scope, path, version, current_id)
          SELECT tenant_id, scope, path, version, id FROM plugin_qian_config_secrets.secret_versions WHERE state = 'current'
          ON CONFLICT (tenant_id, scope, path) DO NOTHING;
        ALTER TABLE plugin_qian_config_secrets.secret_heads ENABLE ROW LEVEL SECURITY;
        ALTER TABLE plugin_qian_config_secrets.secret_heads FORCE ROW LEVEL SECURITY;
        DROP POLICY IF EXISTS secrets_guard ON plugin_qian_config_secrets.secret_heads;
        CREATE POLICY secrets_guard ON plugin_qian_config_secrets.secret_heads AS RESTRICTIVE FOR ALL TO PUBLIC
          USING ({{guard}}) WITH CHECK ({{guard}});
        DROP POLICY IF EXISTS secrets_access ON plugin_qian_config_secrets.secret_heads;
        CREATE POLICY secrets_access ON plugin_qian_config_secrets.secret_heads FOR SELECT TO "{{tenantRole}}", "{{platformRole}}" USING (true);
        REVOKE ALL ON plugin_qian_config_secrets.secret_heads FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
        GRANT SELECT ON plugin_qian_config_secrets.secret_heads TO "{{tenantRole}}", "{{platformRole}}";

        CREATE OR REPLACE FUNCTION plugin_qian_config_secrets.advance_version() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $body$
        BEGIN
          IF NEW.state <> 'pending' OR NEW.envelope_format <> 2 OR
             EXISTS (SELECT 1 FROM plugin_qian_config_secrets.mounted_references WHERE digest = {{SecretMountRegistry.RowDigest("NEW")}}) OR (NEW.previous_until IS NOT NULL AND
             (NEW.previous_until <= statement_timestamp() OR NEW.previous_until > statement_timestamp() + interval '24 hours')) THEN
            RAISE EXCEPTION USING ERRCODE = '23514', MESSAGE = 'invalid secret version';
          END IF;
          INSERT INTO plugin_qian_config_secrets.secret_heads (tenant_id, scope, path, version)
            VALUES (NEW.tenant_id, NEW.scope, NEW.path, 0) ON CONFLICT (tenant_id, scope, path) DO NOTHING;
          UPDATE plugin_qian_config_secrets.secret_heads SET version = NEW.version, current_id = NEW.id
            WHERE tenant_id IS NOT DISTINCT FROM NEW.tenant_id AND scope = NEW.scope AND path = NEW.path AND version = NEW.version - 1;
          IF NOT FOUND THEN RAISE EXCEPTION USING ERRCODE = '23514', MESSAGE = 'invalid secret version'; END IF;
          DELETE FROM plugin_qian_config_secrets.secret_versions WHERE tenant_id IS NOT DISTINCT FROM NEW.tenant_id
            AND scope = NEW.scope AND path = NEW.path AND (state = 'previous' OR state = 'current' AND NEW.previous_until IS NULL);
          IF NEW.previous_until IS NOT NULL THEN
            UPDATE plugin_qian_config_secrets.secret_versions SET state = 'previous', previous_until = NEW.previous_until
              WHERE tenant_id IS NOT DISTINCT FROM NEW.tenant_id AND scope = NEW.scope AND path = NEW.path AND state = 'current';
          END IF;
          UPDATE plugin_qian_config_secrets.secret_versions SET state = 'current', previous_until = NULL WHERE id = NEW.id AND state = 'pending';
          IF NOT FOUND THEN RAISE EXCEPTION USING ERRCODE = '23514', MESSAGE = 'missing pending secret version'; END IF;
          RETURN NEW;
        END
        $body$;
        CREATE OR REPLACE FUNCTION plugin_qian_config_secrets.clear_current() RETURNS trigger
          LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $body$
        BEGIN
          UPDATE plugin_qian_config_secrets.secret_heads SET current_id = NULL
            WHERE tenant_id IS NOT DISTINCT FROM OLD.tenant_id AND scope = OLD.scope AND path = OLD.path AND current_id = OLD.id;
          RETURN OLD;
        END
        $body$;
        REVOKE ALL ON FUNCTION plugin_qian_config_secrets.advance_version(), plugin_qian_config_secrets.clear_current()
          FROM PUBLIC, "{{tenantRole}}", "{{platformRole}}";
        DROP TRIGGER IF EXISTS advance_version ON plugin_qian_config_secrets.secret_versions;
        CREATE TRIGGER advance_version AFTER INSERT ON plugin_qian_config_secrets.secret_versions
          FOR EACH ROW EXECUTE FUNCTION plugin_qian_config_secrets.advance_version();
        DROP TRIGGER IF EXISTS clear_current ON plugin_qian_config_secrets.secret_versions;
        CREATE TRIGGER clear_current AFTER DELETE ON plugin_qian_config_secrets.secret_versions
          FOR EACH ROW EXECUTE FUNCTION plugin_qian_config_secrets.clear_current();
        """;
}
