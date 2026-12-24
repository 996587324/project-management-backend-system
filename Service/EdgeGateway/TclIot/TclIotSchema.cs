using Model.EdgeGateway;
using SqlSugar;

namespace Service;

public static class TclIotSchema
{
    public static void Initialize(ISqlSugarClient db)
    {
        // 可重复升级已有连接；旧连接保持手动令牌模式，自动登录由管理员显式配置。
        db.Ado.ExecuteCommand("""
            IF OBJECT_ID(N'EdgeTclIotConnection', N'U') IS NOT NULL
            BEGIN
              IF COL_LENGTH(N'EdgeTclIotConnection', N'AutoRenew') IS NULL ALTER TABLE EdgeTclIotConnection ADD AutoRenew bit NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'LoginUser') IS NULL ALTER TABLE EdgeTclIotConnection ADD LoginUser nvarchar(128) NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'ProtectedPassword') IS NULL ALTER TABLE EdgeTclIotConnection ADD ProtectedPassword nvarchar(max) NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'RefreshIntervalMinutes') IS NULL ALTER TABLE EdgeTclIotConnection ADD RefreshIntervalMinutes int NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'NextRefreshAtUtc') IS NULL ALTER TABLE EdgeTclIotConnection ADD NextRefreshAtUtc datetime NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'LastRefreshAtUtc') IS NULL ALTER TABLE EdgeTclIotConnection ADD LastRefreshAtUtc datetime NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'RefreshStatus') IS NULL ALTER TABLE EdgeTclIotConnection ADD RefreshStatus varchar(32) NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'RefreshError') IS NULL ALTER TABLE EdgeTclIotConnection ADD RefreshError nvarchar(256) NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'RefreshLeaseOwner') IS NULL ALTER TABLE EdgeTclIotConnection ADD RefreshLeaseOwner varchar(64) NULL;
              IF COL_LENGTH(N'EdgeTclIotConnection', N'RefreshLeaseUntilUtc') IS NULL ALTER TABLE EdgeTclIotConnection ADD RefreshLeaseUntilUtc datetime NULL;
            END
            """);
        db.Ado.ExecuteCommand("""
            IF OBJECT_ID(N'EdgeGatewayRealtimeDeviceSnapshot', N'U') IS NOT NULL
               AND COL_LENGTH(N'EdgeGatewayRealtimeDeviceSnapshot', N'SourceKind') IS NULL
                ALTER TABLE EdgeGatewayRealtimeDeviceSnapshot ADD SourceKind nvarchar(32) NULL;
            """);
        db.CodeFirst.InitTables(typeof(TclIotConnection), typeof(TclIotDevice), typeof(TclIotRecentSnapshot), typeof(TclIotCatalogChange));
        db.Ado.ExecuteCommand("UPDATE EdgeTclIotDevice SET NextCatalogAtUtc=@next WHERE NextCatalogAtUtc IS NULL AND Enabled=1",
            new { next = TclIotService.NextCatalogUtc(DateTime.UtcNow) });
        db.CodeFirst.InitTables(typeof(EdgeSourcePolicy), typeof(EdgeSourceCheckpoint), typeof(EdgeSourceChange),
            typeof(EdgePendingSample), typeof(EdgeOutputSourceCheckpoint));
    }
}
