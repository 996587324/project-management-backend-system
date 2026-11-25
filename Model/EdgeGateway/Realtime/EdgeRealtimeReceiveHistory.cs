using SqlSugar;
namespace Model.EdgeGateway;
[SugarTable("EdgeRealtimeReceiveDailySummary")]
[SugarIndex("UX_RealtimeDaily_Device",nameof(StatDate),OrderByType.Asc,nameof(TenantMark),OrderByType.Asc,nameof(DeviceMark),OrderByType.Asc,nameof(ModelMark),OrderByType.Asc,true)]
public sealed class EdgeRealtimeReceiveDailySummary
{
 [SugarColumn(IsPrimaryKey=true,IsIdentity=true)] public long Id {get;set;}
 public DateTime StatDate {get;set;}
 [SugarColumn(Length=64)] public string TenantMark {get;set;}="";
 [SugarColumn(Length=128)] public string DeviceMark {get;set;}="";
 [SugarColumn(Length=64)] public string ModelMark {get;set;}="";
 public long ReceiveCount {get;set;}
 public long TotalPayloadBytes {get;set;}
 public DateTime FirstReceivedAtUtc {get;set;}
 public DateTime LastReceivedAtUtc {get;set;}
}
public sealed class EdgeRealtimeReceiveRecord
{
 [SugarColumn(IsPrimaryKey=true,Length=32)] public string Id {get;set;}="";
 [SugarColumn(Length=64)] public string TenantMark {get;set;}="";
 [SugarColumn(Length=128)] public string DeviceMark {get;set;}="";
 [SugarColumn(Length=64)] public string ModelMark {get;set;}="";
 [SugarColumn(Length=128,IsNullable=true)] public string? MessageId {get;set;}
 [SugarColumn(IsNullable=true)] public long? SourceTimestamp {get;set;}
 public DateTime ReceivedAtUtc {get;set;}
 public int PayloadBytes {get;set;}
 [SugarColumn(ColumnDataType="nvarchar(max)")] public string PayloadJson {get;set;}="";
 [SugarColumn(Length=24)] public string ProcessingStatus {get;set;}="Received";
}
