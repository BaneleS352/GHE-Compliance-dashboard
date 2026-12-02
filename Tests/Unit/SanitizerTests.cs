using Backend.Services;

namespace Tests.Unit;

/// <summary>
/// Boundary tests for the HTML-stripping sanitizer used on every
/// user-supplied string (the C# counterpart of Node's `xss` call).
/// </summary>
[Category("Unit")]
public sealed class SanitizerTests
{
    [Test]
    public void Strip_removes_html_tags()
    {
        Assert.That(Sanitizer.Strip("<b>Hello</b>"), Is.EqualTo("Hello"));
        Assert.That(Sanitizer.Strip("plain text"), Is.EqualTo("plain text"));
        Assert.That(Sanitizer.Strip("<img src=x onerror=alert(1)>"), Is.Empty);
    }

    [Test]
    public void Strip_removes_tag_bodies_but_keeps_text_content()
    {
        Assert.That(Sanitizer.Strip("<script>alert(1)</script>trailing"), Is.EqualTo("alert(1)trailing"));
    }

    [Test]
    public void Strip_decodes_html_entities()
    {
        Assert.That(Sanitizer.Strip("&lt;b&gt;"), Is.EqualTo("<b>"));
    }

    [Test]
    public void Strip_handles_null_and_empty()
    {
        Assert.That(Sanitizer.Strip(null), Is.Empty);
        Assert.That(Sanitizer.Strip(""), Is.Empty);
    }

    [Test]
    public void StripNullable_collapses_empty_to_null()
    {
        Assert.That(Sanitizer.StripNullable("<x/>"), Is.Null);
        Assert.That(Sanitizer.StripNullable("keep"), Is.EqualTo("keep"));
        Assert.That(Sanitizer.StripNullable(null), Is.Null);
    }

    [TestCase("  spaced  ", "spaced")]
    [TestCase(null, "")]
    [TestCase("", "")]
    public void BoundedSearch_trims_and_caps_at_100_characters(string? input, string expected)
    {
        Assert.That(Sanitizer.BoundedSearch(input), Is.EqualTo(expected));
    }

    [Test]
    public void BoundedSearch_caps_long_input_at_exactly_100_characters()
    {
        var longInput = new string('x', 130) + " tail";
        Assert.That(Sanitizer.BoundedSearch(longInput), Is.EqualTo(new string('x', 100)));
        Assert.That(Sanitizer.BoundedSearch(longInput).Length, Is.EqualTo(100));
    }
}
