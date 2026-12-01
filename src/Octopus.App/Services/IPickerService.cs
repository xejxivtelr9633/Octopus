namespace Octopus.App.Services;

/// <summary>The system pickers, anchored to the main window.</summary>
public interface IPickerService
{
    Task<string?> PickFolderAsync();
    Task<string?> PickFileAsync(string? startDirectory);
    /// <summary>An image file (png, jpg, gif, webp, bmp, ico); null when cancelled.</summary>
    Task<string?> PickImageAsync();

    /// <summary>Prompts for a destination file path to save/export content; null when cancelled or unsupported.</summary>
    Task<string?> SaveFileAsync(string suggestedFileName, string? title = null, string? defaultExtension = null, IReadOnlyList<(string Name, IReadOnlyList<string> Patterns)>? filters = null) =>
        Task.FromResult<string?>(null);
}
