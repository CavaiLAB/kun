-- Runs inside the migrator transaction, after checking that at least one legacy schema exists.
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL row_security = off;

CREATE FUNCTION pg_temp.rename_identifier(value text) RETURNS text LANGUAGE SQL IMMUTABLE STRICT
RETURN regexp_replace(regexp_replace(
  regexp_replace(value, '\mqian-(gateway|platform|operations)\M', 'jiangxin-\1', 'g'),
  '\mplugin_qian_', 'plugin_kun_', 'g'),
  '\mqian([._:-])', 'kun\1', 'g');

DO $naming$
DECLARE
  item record;
  role_name text;
  target_name text;
  policy_name text;
  policy_note text;
  marker jsonb;
  catalog_foreign_keys oid[];
  nondeferrable_catalog_foreign_keys oid[];
BEGIN
  FOR item IN SELECT n.nspname FROM pg_namespace n WHERE starts_with(n.nspname, 'plugin_qian_') ORDER BY 1
  LOOP
    target_name := pg_temp.rename_identifier(item.nspname);
    IF to_regnamespace(target_name) IS NOT NULL THEN
      RAISE EXCEPTION 'Cannot adopt % because % already exists', item.nspname, target_name;
    END IF;
    EXECUTE format('ALTER SCHEMA %I RENAME TO %I', item.nspname, target_name);
  END LOOP;

  -- The appliance may have its own role names. Custom names outside this list are unchanged.
  FOREACH role_name IN ARRAY ARRAY['qian_app','qian_migrator','qian_platform_authz','qian_platform_audit','qian_audit_writer',
      'qian_gateway_audit_platform','qian_gateway_audit_tenant','qian_gateway_audit_writer']
  LOOP
    target_name := pg_temp.rename_identifier(role_name);
    IF to_regrole(role_name) IS NOT NULL THEN
      IF to_regrole(target_name) IS NOT NULL THEN
        RAISE EXCEPTION 'Cannot adopt role % because % already exists', role_name, target_name;
      END IF;
      EXECUTE format('ALTER ROLE %I RENAME TO %I', role_name, target_name);
    END IF;
  END LOOP;

  -- PostgreSQL updates catalog dependencies on rename. Stored function bodies and policy string
  -- operands still need rewriting. Keep owners, granted ACLs, restrictions and policy commands.
  FOR item IN SELECT p.oid, pg_get_functiondef(p.oid) AS definition
    FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
    WHERE starts_with(n.nspname, 'plugin_kun_') AND p.prokind IN ('p','f')
      AND (p.prosrc ~ '\m(qian|plugin_qian)[._:-]' OR array_to_string(p.proconfig, ',') ~ '\mplugin_qian_')
  LOOP
    EXECUTE pg_temp.rename_identifier(item.definition);
  END LOOP;
  FOR item IN SELECT p.oid, n.nspname, c.relname, p.polname,
      pg_get_expr(p.polqual, p.polrelid) AS qualifier, pg_get_expr(p.polwithcheck, p.polrelid) AS check_expr,
      obj_description(p.oid, 'pg_policy') AS note
    FROM pg_policy p JOIN pg_class c ON c.oid = p.polrelid JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE starts_with(n.nspname, 'plugin_kun_')
  LOOP
    policy_name := pg_temp.rename_identifier(item.polname);
    IF policy_name <> item.polname THEN
      EXECUTE format('ALTER POLICY %I ON %I.%I RENAME TO %I', item.polname, item.nspname, item.relname, policy_name);
    END IF;
    IF item.qualifier IS DISTINCT FROM pg_temp.rename_identifier(item.qualifier)
      OR item.check_expr IS DISTINCT FROM pg_temp.rename_identifier(item.check_expr) THEN
      EXECUTE format('ALTER POLICY %I ON %I.%I%s%s', policy_name, item.nspname, item.relname,
        coalesce(' USING (' || pg_temp.rename_identifier(item.qualifier) || ')',''),
        coalesce(' WITH CHECK (' || pg_temp.rename_identifier(item.check_expr) || ')',''));
    END IF;
    IF starts_with(item.note, 'qian-audit-native-v1:') THEN
      marker := pg_temp.rename_identifier(substr(item.note, length('qian-audit-native-v1:') + 1))::jsonb;
      SELECT 'kun-audit-native-v1:' || (marker || jsonb_build_object(
        'installedUsing', pg_get_expr(p.polqual, p.polrelid),
        'installedCheck', coalesce(pg_get_expr(p.polwithcheck, p.polrelid), pg_get_expr(p.polqual, p.polrelid))))::text
      INTO policy_note FROM pg_policy p WHERE p.oid = item.oid;
      EXECUTE format('COMMENT ON POLICY %I ON %I.%I IS %L', policy_name, item.nspname, item.relname, policy_note);
    END IF;
  END LOOP;

  -- Signed registry artifacts keep their original content and digest. Retire the old system
  -- revisions. The existing signed installation job installs the renamed revisions from the image.
  IF to_regclass('plugin_kun_lifecycle.plugin_revisions') IS NOT NULL THEN
    UPDATE plugin_kun_lifecycle.plugin_revisions SET state = 'Retired', row_version = row_version + 1
    WHERE starts_with(plugin_id, 'qian.') AND state <> 'Retired';
  END IF;

  -- The authorization catalog shares its plugin ID with its definition, policy and resource tables.
  -- Defer the affected references while both sides of the composite key are rewritten.
  SELECT array_agg(c.oid), array_agg(c.oid) FILTER (WHERE NOT c.condeferrable)
  INTO catalog_foreign_keys, nondeferrable_catalog_foreign_keys
  FROM pg_constraint c
  JOIN pg_attribute a ON a.attrelid = c.confrelid AND a.attnum = ANY(c.confkey)
  WHERE c.contype = 'f' AND c.confupdtype = 'a' AND a.attname = 'plugin_id'
    AND c.confrelid = to_regclass('plugin_kun_authz.permission_catalogs');
  FOR item IN SELECT c.oid, c.conrelid::regclass AS relation, c.conname, n.nspname
    FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace
    WHERE c.oid = ANY(catalog_foreign_keys)
  LOOP
    IF item.oid = ANY(nondeferrable_catalog_foreign_keys) THEN
      EXECUTE format('ALTER TABLE %s ALTER CONSTRAINT %I DEFERRABLE', item.relation, item.conname);
    END IF;
    EXECUTE format('SET CONSTRAINTS %I.%I DEFERRED', item.nspname, item.conname);
  END LOOP;

  -- Rewrite only identifier-bearing fields. Data, passwords, signed artifacts and audit chains
  -- are retained byte for byte, as are the OpenIddict row IDs referenced by grants and tokens.
  FOR item IN SELECT c.table_schema, c.table_name, c.column_name, c.data_type FROM information_schema.columns c
    JOIN (VALUES
      ('authz','grants','plugin_id permission_code resource_ref'),
      ('authz','roles','platform_permissions source_pack'),
      ('authz','permission_catalogs','plugin_id snapshot'),
      ('authz','permission_definitions','plugin_id code resource'),
      ('authz','policy_packs','plugin_id patterns grants'),
      ('authz','resource_types','plugin_id code'),
      ('authz','tenant_policy_installs','plugin_id'),
      ('capabilities','invoke_receipts','capability_id'),
      ('capabilities','navigation_preferences','resource_key resource_ref'),
      ('registry','scope_patches','plugin entry_id'),
      ('lifecycle','tenant_plugin_installs','plugin_id'),
      ('lifecycle','lifecycle_runs','plugin_id'),
      ('lifecycle','mount_failures','plugin entry_id'),
      ('lifecycle','permission_approvals','plugin_id approved'),
      ('identity','clients','client_id plugin_id scopes resources'),
      ('identity','sessions','client_id'),
      ('identity','connection_grants','client_id scopes'),
      ('identity','connector_flows','client_id'),
      ('identity','consent_requests','client_id'),
      ('identity','login_tickets','client_id'),
      ('identity','logout_deliveries','client_id'),
      ('identity','open_iddict_applications','client_id permissions'),
      ('identity','open_iddict_authorizations','scopes'),
      ('identity','open_iddict_scopes','name resources'),
      ('identity','org_rbac_config','document'),
      ('identity','tenant_plugin_policies','package_id'),
      ('identity','member_plugin_installations','package_id')
    ) AS fields(schema_name, table_name, columns)
      ON c.table_schema = 'plugin_kun_' || fields.schema_name AND c.table_name = fields.table_name
      AND c.column_name = ANY(string_to_array(fields.columns, ' '))
  LOOP
    IF item.data_type = 'ARRAY' THEN
      EXECUTE format('UPDATE %I.%I SET %I = ARRAY(SELECT pg_temp.rename_identifier(v) FROM unnest(%I) AS t(v))
        WHERE %I::text IS DISTINCT FROM pg_temp.rename_identifier(%I::text)',
        item.table_schema,item.table_name,item.column_name,item.column_name,item.column_name,item.column_name);
    ELSE
      EXECUTE format('UPDATE %I.%I SET %I = pg_temp.rename_identifier(%I::text)%s
        WHERE %I::text IS DISTINCT FROM pg_temp.rename_identifier(%I::text)',
        item.table_schema,item.table_name,item.column_name,item.column_name,
        CASE item.data_type WHEN 'jsonb' THEN '::jsonb' ELSE '' END,item.column_name,item.column_name);
    END IF;
  END LOOP;

  -- Validate the rewritten references before restoring their original deferrability.
  FOR item IN SELECT c.oid, c.conrelid::regclass AS relation, c.conname, n.nspname
    FROM pg_constraint c JOIN pg_namespace n ON n.oid = c.connamespace
    WHERE c.oid = ANY(catalog_foreign_keys)
  LOOP
    EXECUTE format('SET CONSTRAINTS %I.%I IMMEDIATE', item.nspname, item.conname);
    IF item.oid = ANY(nondeferrable_catalog_foreign_keys) THEN
      EXECUTE format('ALTER TABLE %s ALTER CONSTRAINT %I NOT DEFERRABLE', item.relation, item.conname);
    END IF;
  END LOOP;
END
$naming$;
