-- V005__security_rbac_2fa_monitoring_audit.sql
-- Adds Dynamic RBAC, Mandatory/Optional 2FA challenges, Security Policies, Application Settings,
-- Tamper-Evident Hash-Chained Audit Logs, Security Alerts, Traffic Buckets, Activity Events,
-- User Sessions, and System Health Samples.
-- Idempotent & safe to re-run; preserves all existing records.

CREATE SCHEMA IF NOT EXISTS "auth_sec";
CREATE SCHEMA IF NOT EXISTS "monitoring";

-- 1. Dynamic RBAC Role & Permission Definitions
CREATE TABLE IF NOT EXISTS "auth_sec"."role_definitions" (
    "Id" character varying(64) NOT NULL PRIMARY KEY,
    "Name" character varying(120) NOT NULL,
    "Description" character varying(500) NULL,
    "IsSystem" boolean NOT NULL DEFAULT false,
    "RequireMfa" boolean NOT NULL DEFAULT false,
    "IsDefault" boolean NOT NULL DEFAULT false,
    "CreatedByUserId" character varying(64) NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_role_definitions_Name" ON "auth_sec"."role_definitions" (lower("Name"));

CREATE TABLE IF NOT EXISTS "auth_sec"."permission_definitions" (
    "Id" character varying(64) NOT NULL PRIMARY KEY,
    "Name" character varying(120) NOT NULL,
    "Category" character varying(80) NOT NULL DEFAULT 'General',
    "Description" character varying(500) NULL,
    "IsSystem" boolean NOT NULL DEFAULT false,
    "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_permission_definitions_Name" ON "auth_sec"."permission_definitions" (lower("Name"));

CREATE TABLE IF NOT EXISTS "auth_sec"."role_permissions" (
    "RoleId" character varying(64) NOT NULL REFERENCES "auth_sec"."role_definitions"("Id") ON DELETE CASCADE,
    "PermissionId" character varying(64) NOT NULL REFERENCES "auth_sec"."permission_definitions"("Id") ON DELETE CASCADE,
    PRIMARY KEY ("RoleId", "PermissionId")
);

CREATE TABLE IF NOT EXISTS "auth_sec"."user_role_assignments" (
    "UserId" character varying(64) NOT NULL REFERENCES "auth_sec"."user_directory"("UserId") ON DELETE CASCADE,
    "RoleId" character varying(64) NOT NULL REFERENCES "auth_sec"."role_definitions"("Id") ON DELETE CASCADE,
    "AssignedByUserId" character varying(64) NULL,
    "AssignedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    PRIMARY KEY ("UserId", "RoleId")
);
CREATE INDEX IF NOT EXISTS "IX_user_role_assignments_RoleId" ON "auth_sec"."user_role_assignments" ("RoleId");

CREATE TABLE IF NOT EXISTS "auth_sec"."user_permission_overrides" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "UserId" character varying(64) NOT NULL REFERENCES "auth_sec"."user_directory"("UserId") ON DELETE CASCADE,
    "PermissionName" character varying(120) NOT NULL,
    "Effect" character varying(16) NOT NULL DEFAULT 'Allow',
    "Reason" character varying(500) NULL,
    "GrantedByUserId" character varying(64) NULL,
    "ExpiresAtUtc" timestamp with time zone NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "CK_user_permission_overrides_effect" CHECK ("Effect" IN ('Allow', 'Deny'))
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_user_permission_overrides_User_Perm" ON "auth_sec"."user_permission_overrides" ("UserId", "PermissionName");

-- 2. Normalized User Sessions & 2FA Challenges
CREATE TABLE IF NOT EXISTS "auth_sec"."user_sessions" (
    "SessionId" character varying(64) NOT NULL PRIMARY KEY,
    "UserId" character varying(64) NOT NULL REFERENCES "auth_sec"."user_directory"("UserId") ON DELETE CASCADE,
    "RefreshTokenHash" character varying(128) NOT NULL,
    "IpAddress" character varying(64) NULL,
    "DeviceInfo" character varying(256) NULL,
    "UserAgent" character varying(512) NULL,
    "StartedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    "LastActivityAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    "ExpiresAtUtc" timestamp with time zone NOT NULL,
    "RevokedAtUtc" timestamp with time zone NULL,
    "RevokedReason" character varying(128) NULL,
    "IsActive" boolean NOT NULL DEFAULT true,
    "MfaVerified" boolean NOT NULL DEFAULT false
);
CREATE INDEX IF NOT EXISTS "IX_user_sessions_User_Active" ON "auth_sec"."user_sessions" ("UserId", "IsActive", "ExpiresAtUtc");
CREATE INDEX IF NOT EXISTS "IX_user_sessions_Active_LastActivity" ON "auth_sec"."user_sessions" ("IsActive", "LastActivityAtUtc");

CREATE TABLE IF NOT EXISTS "auth_sec"."mfa_challenges" (
    "ChallengeId" character varying(64) NOT NULL PRIMARY KEY,
    "TokenHash" character varying(128) NOT NULL,
    "UserId" character varying(64) NOT NULL REFERENCES "auth_sec"."user_directory"("UserId") ON DELETE CASCADE,
    "Purpose" character varying(32) NOT NULL,
    "Method" character varying(32) NOT NULL DEFAULT 'TOTP',
    "FailedAttempts" integer NOT NULL DEFAULT 0,
    "MaxAttempts" integer NOT NULL DEFAULT 5,
    "ExpiresAtUtc" timestamp with time zone NOT NULL,
    "ConsumedAtUtc" timestamp with time zone NULL,
    "CreatedIp" character varying(64) NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    CONSTRAINT "CK_mfa_challenges_purpose" CHECK ("Purpose" IN ('Verify', 'Enroll', 'Reauth'))
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_mfa_challenges_TokenHash" ON "auth_sec"."mfa_challenges" ("TokenHash");
CREATE INDEX IF NOT EXISTS "IX_mfa_challenges_User_Purpose" ON "auth_sec"."mfa_challenges" ("UserId", "Purpose", "ExpiresAtUtc");

CREATE TABLE IF NOT EXISTS "auth_sec"."mfa_email_otps" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "ChallengeId" character varying(64) NOT NULL,
    "UserId" character varying(64) NOT NULL REFERENCES "auth_sec"."user_directory"("UserId") ON DELETE CASCADE,
    "CodeHash" character varying(128) NOT NULL,
    "FailedAttempts" integer NOT NULL DEFAULT 0,
    "ExpiresAtUtc" timestamp with time zone NOT NULL,
    "ConsumedAtUtc" timestamp with time zone NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS "IX_mfa_email_otps_Challenge" ON "auth_sec"."mfa_email_otps" ("ChallengeId", "ExpiresAtUtc");

-- 3. Security Policies & Application Settings
CREATE TABLE IF NOT EXISTS "auth_sec"."security_policies" (
    "PolicyKey" character varying(32) NOT NULL PRIMARY KEY,
    "EnforceAdminMfa" boolean NOT NULL DEFAULT true,
    "EnforceSuperAdminMfa" boolean NOT NULL DEFAULT true,
    "PasswordMinLength" integer NOT NULL DEFAULT 8,
    "PasswordRequireUppercase" boolean NOT NULL DEFAULT true,
    "PasswordRequireLowercase" boolean NOT NULL DEFAULT true,
    "PasswordRequireDigit" boolean NOT NULL DEFAULT true,
    "PasswordRequireSymbol" boolean NOT NULL DEFAULT false,
    "MaxFailedLoginAttempts" integer NOT NULL DEFAULT 5,
    "LockoutDurationMinutes" integer NOT NULL DEFAULT 15,
    "SessionTimeoutMinutes" integer NOT NULL DEFAULT 10080,
    "AccessTokenLifetimeMinutes" integer NOT NULL DEFAULT 120,
    "ReauthTokenLifetimeMinutes" integer NOT NULL DEFAULT 5,
    "AuditRetentionDays" integer NOT NULL DEFAULT 365,
    "TrafficRetentionDays" integer NOT NULL DEFAULT 90,
    "ActivityRetentionDays" integer NOT NULL DEFAULT 180,
    "SpikeRpmThreshold" integer NOT NULL DEFAULT 600,
    "FailedBurstThreshold" integer NOT NULL DEFAULT 25,
    "Error5xxBurstThreshold" integer NOT NULL DEFAULT 15,
    "SlowRequestThresholdMs" integer NOT NULL DEFAULT 1500,
    "UpdatedByUserId" character varying(64) NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
);

CREATE TABLE IF NOT EXISTS "auth_sec"."application_settings" (
    "SettingKey" character varying(120) NOT NULL PRIMARY KEY,
    "Category" character varying(80) NOT NULL DEFAULT 'General',
    "ValueJson" text NOT NULL DEFAULT '{}',
    "Description" character varying(500) NULL,
    "IsSecret" boolean NOT NULL DEFAULT false,
    "UpdatedByUserId" character varying(64) NULL,
    "UpdatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
);

-- 4. Tamper-Evident Append-Only Audit Log (SHA-256 Hash Chain)
CREATE TABLE IF NOT EXISTS "auth_sec"."audit_logs_immutable" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "SequenceNumber" bigint NOT NULL,
    "ActorUserId" character varying(64) NOT NULL,
    "ActorRole" character varying(64) NOT NULL DEFAULT 'System',
    "Action" character varying(120) NOT NULL,
    "ResourceType" character varying(80) NOT NULL DEFAULT 'System',
    "ResourceId" character varying(128) NOT NULL DEFAULT '',
    "Outcome" character varying(24) NOT NULL DEFAULT 'Success',
    "Details" character varying(2000) NOT NULL DEFAULT '',
    "BeforeJson" text NULL,
    "AfterJson" text NULL,
    "IpAddress" character varying(64) NULL,
    "UserAgent" character varying(512) NULL,
    "CorrelationId" character varying(128) NULL,
    "PreviousHash" character varying(64) NOT NULL,
    "RecordHash" character varying(64) NOT NULL,
    "CreatedAtUtc" timestamp with time zone NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_audit_logs_immutable_Seq" ON "auth_sec"."audit_logs_immutable" ("SequenceNumber");
CREATE INDEX IF NOT EXISTS "IX_audit_logs_immutable_CreatedAt" ON "auth_sec"."audit_logs_immutable" ("CreatedAtUtc" DESC);
CREATE INDEX IF NOT EXISTS "IX_audit_logs_immutable_Actor_CreatedAt" ON "auth_sec"."audit_logs_immutable" ("ActorUserId", "CreatedAtUtc" DESC);
CREATE INDEX IF NOT EXISTS "IX_audit_logs_immutable_Action_CreatedAt" ON "auth_sec"."audit_logs_immutable" ("Action", "CreatedAtUtc" DESC);

-- 5. Monitoring: Security Alerts, Traffic Buckets, Activity Events, System Health Samples
CREATE TABLE IF NOT EXISTS "monitoring"."security_alerts" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "AlertType" character varying(80) NOT NULL,
    "Severity" character varying(24) NOT NULL DEFAULT 'Medium',
    "Status" character varying(24) NOT NULL DEFAULT 'Open',
    "Title" character varying(200) NOT NULL,
    "Description" character varying(2000) NOT NULL,
    "SourceIp" character varying(64) NULL,
    "UserId" character varying(64) NULL,
    "Endpoint" character varying(256) NULL,
    "MetadataJson" text NULL,
    "OccurrenceCount" integer NOT NULL DEFAULT 1,
    "FirstSeenAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    "LastSeenAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    "ResolvedByUserId" character varying(64) NULL,
    "ResolvedAtUtc" timestamp with time zone NULL,
    "ResolutionNote" character varying(1000) NULL
);
CREATE INDEX IF NOT EXISTS "IX_security_alerts_Status_Severity" ON "monitoring"."security_alerts" ("Status", "Severity", "LastSeenAtUtc" DESC);
CREATE INDEX IF NOT EXISTS "IX_security_alerts_Type_LastSeen" ON "monitoring"."security_alerts" ("AlertType", "LastSeenAtUtc" DESC);

CREATE TABLE IF NOT EXISTS "monitoring"."traffic_buckets" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "BucketStartUtc" timestamp with time zone NOT NULL,
    "HttpMethod" character varying(16) NOT NULL,
    "Endpoint" character varying(256) NOT NULL,
    "RequestCount" bigint NOT NULL DEFAULT 0,
    "Error4xxCount" bigint NOT NULL DEFAULT 0,
    "Error5xxCount" bigint NOT NULL DEFAULT 0,
    "RateLimitCount" bigint NOT NULL DEFAULT 0,
    "SlowRequestCount" bigint NOT NULL DEFAULT 0,
    "TotalDurationMs" double precision NOT NULL DEFAULT 0,
    "MaxDurationMs" double precision NOT NULL DEFAULT 0,
    "BytesIn" bigint NOT NULL DEFAULT 0,
    "BytesOut" bigint NOT NULL DEFAULT 0
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_traffic_buckets_Window_Method_Endpoint" ON "monitoring"."traffic_buckets" ("BucketStartUtc", "HttpMethod", "Endpoint");
CREATE INDEX IF NOT EXISTS "IX_traffic_buckets_BucketStart" ON "monitoring"."traffic_buckets" ("BucketStartUtc" DESC);

CREATE TABLE IF NOT EXISTS "monitoring"."activity_events" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "UserId" character varying(64) NOT NULL,
    "SessionId" character varying(64) NULL,
    "Role" character varying(48) NOT NULL DEFAULT 'Student',
    "EventType" character varying(80) NOT NULL,
    "Route" character varying(256) NULL,
    "Description" character varying(500) NULL,
    "IpAddress" character varying(64) NULL,
    "MetadataJson" text NULL,
    "OccurredAtUtc" timestamp with time zone NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS "IX_activity_events_OccurredAt" ON "monitoring"."activity_events" ("OccurredAtUtc" DESC);
CREATE INDEX IF NOT EXISTS "IX_activity_events_User_OccurredAt" ON "monitoring"."activity_events" ("UserId", "OccurredAtUtc" DESC);

CREATE TABLE IF NOT EXISTS "monitoring"."system_health_samples" (
    "Id" uuid NOT NULL PRIMARY KEY,
    "CapturedAtUtc" timestamp with time zone NOT NULL DEFAULT now(),
    "CpuUsagePct" double precision NULL,
    "MemoryUsedMb" double precision NOT NULL DEFAULT 0,
    "MemoryTotalMb" double precision NULL,
    "DiskUsedGb" double precision NULL,
    "DiskTotalGb" double precision NULL,
    "ActiveSessions" integer NOT NULL DEFAULT 0,
    "OnlineUsers" integer NOT NULL DEFAULT 0,
    "Rps" double precision NOT NULL DEFAULT 0,
    "AvgLatencyMs" double precision NOT NULL DEFAULT 0,
    "MongoReachable" boolean NOT NULL DEFAULT false,
    "MongoPingMs" double precision NOT NULL DEFAULT 0,
    "SqlReachable" boolean NOT NULL DEFAULT false,
    "SqlPingMs" double precision NOT NULL DEFAULT 0,
    "RedisConnected" boolean NOT NULL DEFAULT false,
    "PendingJobs" bigint NOT NULL DEFAULT 0,
    "DeadLetterCount" bigint NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS "IX_system_health_samples_CapturedAt" ON "monitoring"."system_health_samples" ("CapturedAtUtc" DESC);

-- Seed default security policy row
INSERT INTO "auth_sec"."security_policies" ("PolicyKey")
VALUES ('DEFAULT')
ON CONFLICT ("PolicyKey") DO NOTHING;
