using System.Text.Json;
using Backend.Contracts;

namespace Tests.Unit;

[Category("Unit")]
public sealed class AdminDashboardContractTests
{
    [Test]
    public void Dashboard_response_uses_the_frontend_public_field_names()
    {
        var response = new AdminDashboardResponse(21, 18, 2, 1000m);
        var json = JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var document = JsonDocument.Parse(json);

        Assert.That(document.RootElement.GetProperty("users").GetInt64(), Is.EqualTo(21));
        Assert.That(document.RootElement.GetProperty("declarations").GetInt64(), Is.EqualTo(18));
        Assert.That(document.RootElement.GetProperty("workflows").GetInt64(), Is.EqualTo(2));
        Assert.That(document.RootElement.GetProperty("threshold").GetDecimal(), Is.EqualTo(1000m));
    }
}
