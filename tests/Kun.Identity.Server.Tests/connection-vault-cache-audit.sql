-- 在隔离的本机联调数据库以 psql -XAtq 执行，只返回四个计数。
-- 参数 tenant、member、connector 来自登录后的成员与测试登记。
\set ON_ERROR_STOP on
BEGIN TRANSACTION READ ONLY;
WITH active_grant AS (
    SELECT g.tenant_id, g.membership_id, g.token_version
    FROM plugin_qian_identity.connection_grants g
    JOIN plugin_qian_identity.memberships m
      ON m.tenant_id = g.tenant_id AND m.id = g.membership_id AND m.person_id = g.person_id
    WHERE g.tenant_id = :'tenant' AND g.membership_id = :'member'::uuid
      AND g.connector_id = :'connector' AND g.status = 'active'
), resolves AS (
    SELECT tenant_id, on_behalf_of, actor_id, actor_type, result, resource, payload
    FROM plugin_qian_audit.audit_entries
    WHERE capability_id = 'qian.config:secret:resolve' AND tenant_id IS NOT NULL
)
SELECT (SELECT count(*) FROM active_grant),
       count(*) FILTER (WHERE a.tenant_id = :'tenant' AND a.on_behalf_of = :'member'),
       count(*) FILTER (WHERE a.tenant_id = :'tenant' AND a.on_behalf_of = :'member'
           AND a.actor_type = 'service' AND a.actor_id = 'qian.identity.server' AND a.result = 'success' AND a.resource IS NULL
           AND a.payload = jsonb_build_object('operation', 'resolve', 'allowed', true, 'version', (SELECT token_version FROM active_grant))),
       count(*)
FROM resolves a;
COMMIT;
