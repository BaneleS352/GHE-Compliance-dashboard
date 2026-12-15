using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace GheFixtures;

/// <summary>
/// HTTPS HIS staff-directory stub (port of the inline fixture in
/// <c>Enterprise Compliance Platform/e2e/global-setup.ts</c>). Test-only.
/// </summary>
public static class HisFixture
{
    public const string ExpectedToken = "ghe-e2e-test-token";

    private static readonly Dictionary<string, (string FullName, string Email, string Department, string JobTitle)> Profiles =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["HB-204478"] = ("Nomvula Dlamini", "nomvula@hb.co.za", "Marketing", "Senior Brand Manager"),
            ["HB-10001"] = ("Sipho Nkosi", "sipho@hb.co.za", "Marketing", "Line Manager"),
        };

    public static IResult Handle(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) ||
            !string.Equals(request.Path, "/staff", StringComparison.Ordinal) ||
            request.Headers.Authorization != $"Bearer {ExpectedToken}")
        {
            return NotFound();
        }

        var employeeCode = request.Query["employeeId"].FirstOrDefault()
            ?? request.Query["employeeCode"].FirstOrDefault();
        if (employeeCode is null || !Profiles.TryGetValue(employeeCode, out var profile))
        {
            return NotFound();
        }

        return Results.Json(new JsonObject
        {
            ["success"] = true,
            ["data"] = new JsonArray(new JsonObject
            {
                ["employeeCode"] = employeeCode,
                ["fullName"] = profile.FullName,
                ["email"] = profile.Email,
                ["departmentName"] = profile.Department,
                ["jobTitle"] = profile.JobTitle,
                ["companyName"] = "Hollywoodbets Group",
                ["branchName"] = "HOLLYWOODBETS",
                ["managerEmployeeCode"] = employeeCode == "HB-204478" ? "HB-10001" : "",
                ["salaryManagerEmployeeCode"] = employeeCode == "HB-204478" ? "HB-10001" : "",
                ["salaryManagerEntityCode"] = employeeCode == "HB-204478" ? "2951" : "",
                ["employmentStatus"] = "Active",
                ["employmentType"] = "Permanent",
            }),
        });
    }

    private static IResult NotFound() => Results.Json(
        new JsonObject { ["success"] = false, ["data"] = new JsonArray() },
        statusCode: StatusCodes.Status404NotFound);
}
