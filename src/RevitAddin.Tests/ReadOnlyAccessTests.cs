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
        var broken = AuditConfig.Parse("""{"ACCESS":"read_only",}""");
        Assert.True(broken.ReadOnly);
        Assert.NotEmpty(broken.Errors);
        Assert.False(AuditConfig.Parse("""{"enabled":true,}""").ReadOnly);
        Assert.False(AuditConfig.Parse("""{"access":"read_write"}""").ReadOnly);
        Assert.True(AuditConfig.Parse("""{"access":"read_only","enabled":false}""").ReadOnly);
        var invalid = AuditConfig.Parse("""{"access":"typo"}""");
        Assert.True(invalid.ReadOnly);
        Assert.NotEmpty(invalid.Errors);
        Assert.Equal(403, McpHttpServer.StatusForResult(JsonResult.Error("read_only", "denied")));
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
