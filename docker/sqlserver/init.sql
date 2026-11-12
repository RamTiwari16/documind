-- One-shot initialisation, run by the `sqlserver-init` compose service AS `sa`.
-- It creates the DocuMind database and a LEAST-PRIVILEGE login for the API, so the API never connects as `sa`:
--   documind_app is db_owner of the DocuMind database ONLY (it can create and migrate its own tables, nothing else on the server).
-- Idempotent: safe to run on every `docker compose up`. $(MSSQL_APP_PASSWORD) is read from the container environment
-- by sqlcmd; the password is never written to a file or a command line.

IF DB_ID(N'DocuMind') IS NULL
    CREATE DATABASE [DocuMind];
GO

IF SUSER_ID(N'documind_app') IS NULL
    CREATE LOGIN [documind_app] WITH PASSWORD = N'$(MSSQL_APP_PASSWORD)', CHECK_POLICY = ON;
ELSE
    ALTER LOGIN [documind_app] WITH PASSWORD = N'$(MSSQL_APP_PASSWORD)';
GO

USE [DocuMind];
GO

IF USER_ID(N'documind_app') IS NULL
    CREATE USER [documind_app] FOR LOGIN [documind_app];
GO

ALTER ROLE db_owner ADD MEMBER [documind_app];
GO
