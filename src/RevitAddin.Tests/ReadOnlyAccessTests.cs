using RevitMCPAddin.Commands;
using RevitMCPAddin.Server;
using Xunit;

namespace RevitMCPAddin.Tests;

public class ReadOnlyAccessTests
{
    [Fact]
    public void Access_is_independent_of_logging()
    {
        Assert.False(AuditConfig.Parse(null).ReadOnly);
        Assert.True(AuditConfig.Parse("""{"Access":"read_only"}""").ReadOnly);
        Assert.False(AuditConfig.Parse("""{"access":"read_write"}""").ReadOnly);
        Assert.True(AuditConfig.Parse("""{"access":"read_only","enabled":false}""").ReadOnly);
        var invalid = AuditConfig.Parse("""{"access":"typo"}""");
        Assert.True(invalid.ReadOnly);
        Assert.NotEmpty(invalid.Errors);
        Assert.Equal(403, McpHttpServer.StatusForResult(JsonResult.Error("read_only", "denied")));
    }

    [Fact]
    public void Missing_file_uses_read_write()
    {
        var settings = AuditConfig.LoadFromPath(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()));
        Assert.False(settings.ReadOnly);
        Assert.Empty(settings.Errors);
    }

    [Fact]
    public void Unreadable_file_uses_read_only()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var settings = AuditConfig.LoadFromPath(path);
            Assert.True(settings.ReadOnly);
            Assert.Contains("read-only", Assert.Single(settings.Errors));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("""{access:"read_only"}""", true)]
    [InlineData("""{'access':'read_only'}""", true)]
    [InlineData("""{"access: "read_only"}""", true)]
    [InlineData("""{"access" "read_only"}""", true)]
    [InlineData("""{"ACCESS":"read_only",}""", true)]
    [InlineData("""{"enabled":true,}""", false)]
    [InlineData("""{"inaccessible":true,}""", false)]
    public void Malformed_json_uses_read_only_when_it_mentions_access(string json, bool expected)
    {
        var settings = AuditConfig.Parse(json);
        Assert.Equal(expected, settings.ReadOnly);
        Assert.NotEmpty(settings.Errors);
    }

    [Fact]
    public void Preflight_rejects_the_whole_batch_before_navigation()
    {
        var registry = new CommandRegistry();
        IRevitCommand[] allowed = { new ListLevelsCommand(), new OpenViewCommand(),
            new SelectElementsCommand(), new ZoomToElementsCommand() };
        foreach (var command in allowed) registry.Register(command);
        var names = allowed.Select(c => c.Name).ToArray();
        Assert.Null(ReadOnlyAccess.FirstDenied(registry, names));
        IRevitCommand[] denied = { new SaveAsCommand(), new ExportViewPdfCommand(),
            new ExportIfcCommand(), new CreateLevelCommand(), new OpenDocumentCommand(),
            new IsolateElementsInViewCommand(), new CloseDocumentCommand() };
        foreach (var command in denied)
        {
            registry.Register(command);
            Assert.Equal(command.Name, ReadOnlyAccess.FirstDenied(registry, names.Append(command.Name)));
        }
    }
}
