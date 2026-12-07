SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @lock int;
EXEC @lock=sys.sp_getapplock @Resource=N'AccessControl.ISMS',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=15000;
IF @lock<0 THROW 51000,'Cannot acquire schema lock',1;
IF OBJECT_ID('Sec.Users','U') IS NULL OR OBJECT_ID('Sec.RefreshTokens','U') IS NULL
    THROW 51000,'Expected AccessControl account schema',1;
IF COL_LENGTH('Sec.Users','PolicyStartUtc') IS NULL
BEGIN
    ALTER TABLE Sec.Users ADD PolicyStartUtc datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
        LastPasswordChangeUtc datetime2 NULL, LockedUntilUtc datetime2 NULL,
        FailedLoginAttempts int NOT NULL DEFAULT 0, MustChangePassword bit NOT NULL DEFAULT 0,
        PasswordHistory nvarchar(max) NOT NULL DEFAULT N'[]', SecurityStamp uniqueidentifier NOT NULL DEFAULT NEWID(),
        AccountVersion rowversion NOT NULL;
    ALTER TABLE Sec.RefreshTokens ADD SecurityStamp uniqueidentifier NULL, IsSso bit NOT NULL DEFAULT 0;
END;
IF COL_LENGTH('Sec.Users','AccountVersion') IS NULL OR COL_LENGTH('Sec.RefreshTokens','IsSso') IS NULL
    THROW 51000,'Incomplete account policy schema',1;
COMMIT;