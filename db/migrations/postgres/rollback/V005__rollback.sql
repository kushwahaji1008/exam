-- V005__rollback.sql
-- Reverses V005__security_rbac_2fa_monitoring_audit.sql safely.

DROP TABLE IF EXISTS "monitoring"."system_health_samples";
DROP TABLE IF EXISTS "monitoring"."activity_events";
DROP TABLE IF EXISTS "monitoring"."traffic_buckets";
DROP TABLE IF EXISTS "monitoring"."security_alerts";

DROP TABLE IF EXISTS "auth_sec"."audit_logs_immutable";
DROP TABLE IF EXISTS "auth_sec"."application_settings";
DROP TABLE IF EXISTS "auth_sec"."security_policies";
DROP TABLE IF EXISTS "auth_sec"."mfa_email_otps";
DROP TABLE IF EXISTS "auth_sec"."mfa_challenges";
DROP TABLE IF EXISTS "auth_sec"."user_sessions";
DROP TABLE IF EXISTS "auth_sec"."user_permission_overrides";
DROP TABLE IF EXISTS "auth_sec"."user_role_assignments";
DROP TABLE IF EXISTS "auth_sec"."role_permissions";
DROP TABLE IF EXISTS "auth_sec"."permission_definitions";
DROP TABLE IF EXISTS "auth_sec"."role_definitions";

DROP SCHEMA IF EXISTS "monitoring";
