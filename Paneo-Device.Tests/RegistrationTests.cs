using System.Text.Json;

namespace Paneo.Device.Tests;

public class RegistrationTests
{
    static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public void ParsesStringAndNumericStatus()
    {
        Assert.Equal(Decision.Pending, Registrar.ParseStatus(Json("\"Pending\"")));
        Assert.Equal(Decision.Approved, Registrar.ParseStatus(Json("\"approved\"")));
        Assert.Equal(Decision.Rejected, Registrar.ParseStatus(Json("\"Rejected\"")));
        Assert.Equal(Decision.Approved, Registrar.ParseStatus(Json("1")));
        Assert.Throws<InvalidDataException>(() => Registrar.ParseStatus(Json("\"foo\"")));
    }
}
