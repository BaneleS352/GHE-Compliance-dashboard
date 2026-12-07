namespace Backend.Contracts;

public sealed record StatusBreakdownRow(string Status, long Count, decimal TotalValue);

public sealed record CounterpartyConcentrationRow(
    string Counterparty, long Count, decimal TotalValue, decimal AvgValue);

public sealed record SlaSummaryRow(string Role, decimal Avg, decimal Min, decimal Max, long Count);

public sealed record HighValueRow(
    string Employee,
    string LineManager,
    int DeclarationCount,
    decimal TotalValue,
    decimal AverageValue,
    decimal TotalGift,
    decimal TotalHospitality,
    decimal TotalEntertainment,
    string MostFrequentSupplier);

public sealed record ReportListRow(
    string Id,
    string Employee,
    string Department,
    string Type,
    string Counterparty,
    decimal Value,
    string EventDate,
    string SubmittedDate,
    string Status);

public sealed record ExcelExportResult(
    byte[] Content,
    string ContentType,
    string FileName);

public sealed record DocumentProtectionResult(
    byte[] ProtectedContent,
    string ContentType);
