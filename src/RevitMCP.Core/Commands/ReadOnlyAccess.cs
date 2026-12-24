namespace RevitMCPAddin.Commands;

/// <summary>Check the entire request before running even the first UI action.</summary>
public static class ReadOnlyAccess
{
    public static bool Allows(IRevitCommand command) => command switch
    {
        ExportViewPdfCommand => false, // writes a file even though it does not edit the model
        SelectElementsCommand or ZoomToElementsCommand or OpenViewCommand => true,
        _ => command.IsReadOnly && command.Execution == ExecutionKind.ReadOnly,
    };

    public static string? FirstDenied(CommandRegistry registry, IEnumerable<string> names)
    {
        foreach (var name in names)
            if (registry.TryGet(name, out var command) && command != null && !Allows(command))
                return name;
        return null; // Unknown names are rejected by the regular dispatcher.
    }
}
