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
        LastPasswordChangeDate datetime2 NULL, LockedUntilUtc datetime2 NULL,
        AccessFailedCount int NOT NULL DEFAULT 0, ChangePasswordAtFirstLogin bit NOT NULL DEFAULT 0,
        PasswordHistory nvarchar(max) NOT NULL DEFAULT N'[]', SecurityStamp uniqueidentifier NOT NULL DEFAULT NEWID(),
        AccountVersion rowversion NOT NULL;
    ALTER TABLE Sec.RefreshTokens ADD SecurityStamp uniqueidentifier NULL, IsSso bit NOT NULL DEFAULT 0;
END;
IF COL_LENGTH('Sec.Users','AccountVersion') IS NULL OR COL_LENGTH('Sec.RefreshTokens','IsSso') IS NULL
    THROW 51000,'Incomplete account policy schema',1;
IF COL_LENGTH('Sec.Users','FailedLoginAttempts') IS NOT NULL AND COL_LENGTH('Sec.Users','AccessFailedCount') IS NULL
    EXEC sys.sp_rename N'Sec.Users.FailedLoginAttempts', N'AccessFailedCount', N'COLUMN';
IF COL_LENGTH('Sec.Users','FailedLoginAttempts') IS NOT NULL OR COL_LENGTH('Sec.Users','AccessFailedCount') IS NULL
    THROW 51000,'Unexpected account schema for AccessFailedCount',1;
IF COL_LENGTH('Sec.Users','LastPasswordChangeUtc') IS NOT NULL AND COL_LENGTH('Sec.Users','LastPasswordChangeDate') IS NULL
    EXEC sys.sp_rename N'Sec.Users.LastPasswordChangeUtc', N'LastPasswordChangeDate', N'COLUMN';
IF COL_LENGTH('Sec.Users','LastPasswordChangeUtc') IS NOT NULL OR COL_LENGTH('Sec.Users','LastPasswordChangeDate') IS NULL
    THROW 51000,'Unexpected account schema for LastPasswordChangeDate',1;
IF COL_LENGTH('Sec.Users','MustChangePassword') IS NOT NULL AND COL_LENGTH('Sec.Users','ChangePasswordAtFirstLogin') IS NULL
    EXEC sys.sp_rename N'Sec.Users.MustChangePassword', N'ChangePasswordAtFirstLogin', N'COLUMN';
IF COL_LENGTH('Sec.Users','MustChangePassword') IS NOT NULL OR COL_LENGTH('Sec.Users','ChangePasswordAtFirstLogin') IS NULL
    THROW 51000,'Unexpected account schema for ChangePasswordAtFirstLogin',1;
IF COL_LENGTH('Sec.Users','LastLogin') IS NOT NULL AND COL_LENGTH('Sec.Users','LastLoginDate') IS NULL
    EXEC sys.sp_rename N'Sec.Users.LastLogin', N'LastLoginDate', N'COLUMN';
IF COL_LENGTH('Sec.Users','LockedUntilUtc') IS NOT NULL AND COL_LENGTH('Sec.Users','PasswordLockedUntil') IS NULL
    EXEC sys.sp_rename N'Sec.Users.LockedUntilUtc', N'PasswordLockedUntil', N'COLUMN';
IF COL_LENGTH('Sec.Users','LastLoginDate') IS NULL OR COL_LENGTH('Sec.Users','PasswordLockedUntil') IS NULL
    THROW 51000,'Missing ISMS login or lockout columns',1;
IF COL_LENGTH('Sec.Users','RequireLoginOtp') IS NULL
    ALTER TABLE Sec.Users ADD RequireLoginOtp bit NOT NULL CONSTRAINT DF_Users_RequireLoginOtp DEFAULT 0;
EXEC(N'ALTER TABLE Sec.Users ALTER COLUMN PasswordLockedUntil datetime2(3) NULL;
       UPDATE Sec.Users SET IsActive=0, AccessFailedCount=5, SecurityStamp=NEWID()
       WHERE IsActive=1 AND PasswordLockedUntil>SYSUTCDATETIME();');
COMMIT;
GO
CREATE OR ALTER PROCEDURE [Sec].[ResetUsersDueToISMS]
    @UserId bigint,
    @ExpectedRowVersion binary(8),
    @PasswordHash nvarchar(500),
    @PasswordHistory nvarchar(max),
    @Now datetime2,
    @Updated bit OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET @Updated = 0;
    BEGIN TRANSACTION;

    UPDATE Sec.Users
    SET IsActive = 1,
        AccessFailedCount = 0,
        PasswordLockedUntil = NULL,
        PolicyStartUtc = @Now,
        LastPasswordChangeDate = @Now,
        PasswordHash = @PasswordHash,
        PasswordHistory = @PasswordHistory,
        ChangePasswordAtFirstLogin = 1,
        SecurityStamp = NEWID()
    WHERE UserId = @UserId AND AccountVersion = @ExpectedRowVersion;

    IF @@ROWCOUNT = 1
    BEGIN
        UPDATE Sec.RefreshTokens SET IsRevoked = 1
        WHERE UserId = @UserId AND IsRevoked = 0;

        SET @Updated = 1;
    END;

    COMMIT TRANSACTION;
END;
GO
