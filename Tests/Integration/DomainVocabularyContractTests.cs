using System.Text.Json;
using System.Text.RegularExpressions;
using Backend.Security;
using Backend.Services;
using Tests.Support;

namespace Tests.Integration;

/// <summary>
/// Cross-language vocabulary contract (docs/SINGLE-SOURCE-OF-TRUTH-AUDIT.md
/// F4-F6/F12): the checked-in <c>contracts/domain-vocabulary.json</c>, the C#
/// constants, the PostgreSQL CHECK constraints, and (in the SPA suite) the TS
/// constants must agree. A change anywhere without the others fails here.
/// </summary>
[Category("Integration")]
[Category("Database")]
public sealed partial class DomainVocabularyContractTests : PostgresFixture
{
    protected override string DatabaseName => "ghe_dotnet_vocabulary";

    [GeneratedRegex("'([A-Za-z]+)'::text")]
    private static partial Regex QuotedValues();

    private static JsonElement Contract()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "contracts", "domain-vocabulary.json");
            if (File.Exists(candidate))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(candidate));
                return document.RootElement.Clone();
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("contracts/domain-vocabulary.json was not found above the test directory.");
    }

    private static string[] Expected(string property) =>
        Contract().GetProperty(property).EnumerateArray().Select(value => value.GetString()!).ToArray();

    [Test]
    public void CSharp_constants_match_the_contract()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DeclarationStatus.All, Is.EquivalentTo(Expected("declarationStatus")));
            Assert.That(DeclarationType.All, Is.EquivalentTo(Expected("declarationType")));
            Assert.That(WorkflowStepStatus.All, Is.EquivalentTo(Expected("workflowStepStatus")));
            Assert.That(
                new[]
                {
                    UserAccessPolicy.AdminRole, UserAccessPolicy.ApproverRole, UserAccessPolicy.TeamMemberRole,
                },
                Is.EquivalentTo(Expected("userRole")));
        });
    }

    [Test]
    public async Task Database_check_constraints_match_the_contract()
    {
        var declarationStatus = await ConstraintValuesAsync("Declaration", "Draft");
        var declarationType = await ConstraintValuesAsync("Declaration", "Gift");
        var stepStatus = await ConstraintValuesAsync("WorkflowInstanceStep", "skipped");

        Assert.Multiple(() =>
        {
            Assert.That(declarationStatus, Is.EquivalentTo(Expected("declarationStatus")));
            Assert.That(declarationType, Is.EquivalentTo(Expected("declarationType")));
            Assert.That(stepStatus, Is.EquivalentTo(Expected("workflowStepStatus")));
        });
    }

    [Test]
    public void Every_contract_list_is_unique()
    {
        foreach (var property in new[] { "declarationStatus", "declarationType", "userRole", "workflowStepStatus" })
        {
            var values = Expected(property);
            Assert.That(values.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(values.Length), property);
        }
    }

    private async Task<string[]> ConstraintValuesAsync(string table, string marker)
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var command = new Npgsql.NpgsqlCommand("""
            SELECT pg_get_constraintdef(con.oid)
            FROM pg_catalog.pg_constraint con
            JOIN pg_catalog.pg_class c ON c.oid = con.conrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relname = $1 AND con.contype = 'c'
              AND pg_get_constraintdef(con.oid) LIKE $2
            """, connection);
        command.Parameters.AddWithValue(table);
        command.Parameters.AddWithValue($"%{marker}%");
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            Assert.Fail($"No CHECK constraint containing '{marker}' on {table}");
        }

        return QuotedValues().Matches(reader.GetString(0))
            .Select(match => match.Groups[1].Value)
            .ToArray();
    }
}
