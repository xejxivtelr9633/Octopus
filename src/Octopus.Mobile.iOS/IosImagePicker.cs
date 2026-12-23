using Octopus.Mobile.Conversations;
using Octopus.Mobile.Localization;
using PhotosUI;

namespace Octopus.Mobile.iOS;

/// <summary>
/// The system photo picker on iOS. AwAUI's storage picker opens the Files app, where the photo library does not appear;
/// <see cref="PHPickerViewController"/> shows it and needs no photo-library permission prompt.
/// </summary>
internal static class IosImagePicker
{
    private const long MaxReadBytes = 64L * 1024 * 1024;
    private static readonly Lock Gate = new();
    private static PickerDelegate? s_activeDelegate;

    public static Task<PickedFile?> PickAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<PickedFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.ThrowIfCancellationRequested();
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            PickerDelegate? pickerDelegate = null;
            try
            {
                var presenter = FindTopViewController();
                if (presenter is null
                    || presenter.View?.Window is null
                    || presenter.IsBeingDismissed
                    || presenter.PresentedViewController is not null)
                {
                    tcs.TrySetResult(null);
                    return;
                }

                var configuration = new PHPickerConfiguration
                {
                    Filter = PHPickerFilter.ImagesFilter,
                    SelectionLimit = 1,
                    PreferredAssetRepresentationMode = PHPickerConfigurationAssetRepresentationMode.Current,
                };
                var picker = new PHPickerViewController(configuration);
                pickerDelegate = new PickerDelegate(tcs);
                lock (Gate)
                {
                    if (s_activeDelegate is not null)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }
                    s_activeDelegate = pickerDelegate;
                }

                picker.Delegate = pickerDelegate;
                if (picker.PresentationController is { } presentationController)
                    presentationController.Delegate = pickerDelegate.DismissalDelegate;
                presenter.PresentViewController(picker, animated: true, completionHandler: null);
            }
            catch (Exception e)
            {
                if (pickerDelegate is not null) ClearActive(pickerDelegate);
                Report("The photo picker could not open", e);
                tcs.TrySetException(new IOException(MobileLangResources.Get(MobileLangResourceKind.PhotoPickerOpenFailed), e));
            }
        });
        return tcs.Task;
    }

    private static void ClearActive(PickerDelegate pickerDelegate)
    {
        lock (Gate)
        {
            if (ReferenceEquals(s_activeDelegate, pickerDelegate)) s_activeDelegate = null;
        }
    }

    private static async Task<PickedFile?> ReadAsync(PHPickerResult result)
    {
        var provider = result.ItemProvider;
        var loaded = await LoadAsync(provider).ConfigureAwait(false);
        if (loaded is not { } choice) return null;
        var (type, data) = choice;
        using (data)
        {
            if ((long)data.Length > MaxReadBytes) throw new AttachmentTooLargeException();

            var bytes = data.ToArray();
            var name = NameWithExtension(provider.SuggestedName, type);
            return new PickedFile(name, bytes);
        }
    }

    /// <summary>Loads the first representation the picker can actually produce; an HDR HEIC often also lists JPEG, but one of them can fail.</summary>
    private static async Task<(string Type, NSData Data)?> LoadAsync(NSItemProvider provider)
    {
        Exception? error = null;
        var identifiers = provider.RegisteredTypeIdentifiers.Distinct().ToArray();
        var imageTypes = identifiers.Where(IsImageType).ToArray();
        foreach (var type in imageTypes.Length > 0 ? imageTypes : identifiers)
        {
            try
            {
                var data = await provider.LoadDataRepresentationAsync(type).ConfigureAwait(false);
                if (data is not null && data.Length > 0) return (type, data);
            }
            catch (Exception e)
            {
                error = e;
            }
        }
        if (error is not null) throw new IOException(MobileLangResources.Get(MobileLangResourceKind.PhotoPickerReadFailed), error);
        return null;
    }

    private static bool IsImageType(string type)
    {
        using var uniformType = UniformTypeIdentifiers.UTType.CreateFromIdentifier(type);
        return uniformType?.ConformsTo(UniformTypeIdentifiers.UTTypes.Image) == true;
    }

    /// <summary>The picture upright, its longer side at most <paramref name="maxEdge"/>, on white, as a JPEG; null when it cannot be read.</summary>
    public static byte[]? Shrink(byte[] data, int maxEdge)
    {
        try
        {
            using var input = NSData.FromArray(data);
            using var image = UIImage.LoadFromData(input, 1);
            if (image is null) return null;

            // Size already accounts for the EXIF orientation, and drawing applies it.
            var scale = Math.Min(1, maxEdge / Math.Max(image.Size.Width, image.Size.Height));
            var size = new CGSize(Math.Max(1, Math.Round(image.Size.Width * scale)), Math.Max(1, Math.Round(image.Size.Height * scale)));
            using var format = new UIGraphicsImageRendererFormat { Scale = 1, Opaque = true };
            using var renderer = new UIGraphicsImageRenderer(size, format);
            var bounds = new CGRect(CGPoint.Empty, size);
            using var output = renderer.CreateJpeg((System.Runtime.InteropServices.NFloat)0.85, context =>
            {
                UIColor.White.SetFill();
                context.FillRect(bounds);
                image.Draw(bounds);
            });
            return output.ToArray();
        }
        catch (Exception e)
        {
            Report("The photo could not be made smaller", e);
            return null;
        }
    }

    private static void Report(string message, Exception error) => Console.Error.WriteLine($"[Octopus.Photo] {message}: {error.Message}");

    private static string NameWithExtension(string? suggestedName, string type)
    {
        var file = Path.GetFileName(suggestedName ?? "");
        if (file.Length == 0) file = "picture";
        var extension = Extension(type);
        if (extension is not null && !Path.GetExtension(file).Equals(extension, StringComparison.OrdinalIgnoreCase))
            file = Path.ChangeExtension(file, extension);
        if (Path.GetExtension(file).Length == 0) file += extension ?? ".image";
        return file;
    }

    private static string? Extension(string type) => type switch
    {
        "public.png" => ".png",
        "public.jpeg" => ".jpg",
        "com.compuserve.gif" => ".gif",
        "org.webmproject.webp" or "org.webpproject.webp" => ".webp",
        "public.heic" => ".heic",
        "public.heif" => ".heif",
        "public.tiff" => ".tiff",
        "com.microsoft.bmp" => ".bmp",
        _ => null,
    };

    private static UIViewController? FindTopViewController()
    {
        UIWindow? window = null;
        foreach (var scene in UIApplication.SharedApplication.ConnectedScenes)
        {
            if (scene is UIWindowScene windowScene && windowScene.ActivationState == UISceneActivationState.ForegroundActive)
            {
                window = windowScene.Windows.FirstOrDefault(w => w.IsKeyWindow) ?? windowScene.Windows.FirstOrDefault();
                if (window is not null) break;
            }
        }
        var current = window?.RootViewController;
        while (current?.PresentedViewController is { } presented)
        {
            current = presented;
        }
        return current;
    }

    private sealed class PickerDelegate : PHPickerViewControllerDelegate
    {
        private const int Waiting = 0;
        private const int Done = 1;
        private const int Reading = 2;

        private readonly TaskCompletionSource<PickedFile?> _tcs;
        private int _state;

        public PickerDelegate(TaskCompletionSource<PickedFile?> tcs)
        {
            _tcs = tcs;
            DismissalDelegate = new PresentationDismissalDelegate(Cancel);
        }

        public IUIAdaptivePresentationControllerDelegate DismissalDelegate { get; }

        public override void DidFinishPicking(PHPickerViewController picker, PHPickerResult[] results)
        {
            try
            {
                var result = results.FirstOrDefault();
                if (result is null)
                {
                    picker.DismissViewController(animated: true, completionHandler: null);
                    Cancel();
                    return;
                }

                // The programmatic close after a selection also raises DidDismiss; Reading tells it apart from a swipe-away cancellation.
                if (Interlocked.CompareExchange(ref _state, Reading, Waiting) != Waiting)
                {
                    picker.DismissViewController(animated: true, completionHandler: null);
                    return;
                }

                picker.DismissViewController(animated: true, completionHandler: null);
                ClearActive(this);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        Complete(await ReadAsync(result).ConfigureAwait(false));
                    }
                    catch (Exception e) when (e is AttachmentTooLargeException or InvalidDataException or IOException)
                    {
                        Fail(e);
                    }
                    catch (Exception e)
                    {
                        Report("The picked photo could not be read", e);
                        Fail(new IOException(MobileLangResources.Get(MobileLangResourceKind.PhotoPickerReadFailed), e));
                    }
                });
            }
            catch (Exception e)
            {
                Report("The photo picker did not complete", e);
                ClearActive(this);
                if (Interlocked.Exchange(ref _state, Done) != Done) _tcs.TrySetResult(null);
            }
        }

        private void Cancel()
        {
            ClearActive(this);
            if (Interlocked.CompareExchange(ref _state, Done, Waiting) == Waiting) _tcs.TrySetResult(null);
        }

        private void Complete(PickedFile? image)
        {
            if (Interlocked.CompareExchange(ref _state, Done, Reading) == Reading) _tcs.TrySetResult(image);
        }

        private void Fail(Exception error)
        {
            if (Interlocked.CompareExchange(ref _state, Done, Reading) == Reading) _tcs.TrySetException(error);
        }
    }

    private sealed class PresentationDismissalDelegate(Action dismissed) : UIAdaptivePresentationControllerDelegate
    {
        public override void DidDismiss(UIPresentationController presentationController) => dismissed();
    }
}
