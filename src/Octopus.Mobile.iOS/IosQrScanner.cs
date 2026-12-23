using AVFoundation;
using CoreAnimation;
using CoreFoundation;
using Octopus.Mobile.Localization;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Native iOS QR code scanner powered by Apple's <see cref="AVFoundation"/> framework (zero third-party dependencies,
/// NativeAOT-safe). Presents a full-screen modal camera viewfinder with torch toggle and resolves when a QR code is
/// detected or the user cancels.
/// </summary>
internal static class IosQrScanner
{
    public static Task<string?> ScanAsync()
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() => _ = PresentAsync(tcs));
        return tcs.Task;
    }

    private static async Task PresentAsync(TaskCompletionSource<string?> tcs)
    {
        try
        {
            var status = AVCaptureDevice.GetAuthorizationStatus(AVAuthorizationMediaType.Video);
            if (status == AVAuthorizationStatus.NotDetermined)
            {
                var granted = await AVCaptureDevice.RequestAccessForMediaTypeAsync(AVAuthorizationMediaType.Video).ConfigureAwait(false);
                status = granted ? AVAuthorizationStatus.Authorized : AVAuthorizationStatus.Denied;
            }

            UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            {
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

                    if (status != AVAuthorizationStatus.Authorized)
                    {
                        ShowPermissionAlert(presenter, tcs);
                        return;
                    }

                    if (AVCaptureDevice.GetDefaultDevice(AVMediaTypes.Video) is null)
                    {
                        ShowUnavailableAlert(presenter, tcs);
                        return;
                    }

                    var controller = new QrScannerViewController(tcs)
                    {
                        ModalPresentationStyle = UIModalPresentationStyle.FullScreen,
                    };
                    presenter.PresentViewController(controller, animated: true, completionHandler: null);
                }
                catch
                {
                    tcs.TrySetResult(null);
                }
            });
        }
        catch
        {
            tcs.TrySetResult(null);
        }
    }

    private static string Text(MobileLangResourceKind kind) => MobileLangResources.Get(kind);

    private static void ShowPermissionAlert(UIViewController presenter, TaskCompletionSource<string?> tcs)
    {
        var title = Text(MobileLangResourceKind.QrScannerCameraRequired);
        var message = Text(MobileLangResourceKind.QrScannerCameraHint);
        var alert = UIAlertController.Create(title, message, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create(Text(MobileLangResourceKind.Cancel), UIAlertActionStyle.Cancel, _ => tcs.TrySetResult(null)));
        alert.AddAction(UIAlertAction.Create(Text(MobileLangResourceKind.QrScannerOpenSettings), UIAlertActionStyle.Default, _ =>
        {
            tcs.TrySetResult(null);
            if (NSUrl.FromString(UIApplication.OpenSettingsUrlString) is { } url)
            {
                UIApplication.SharedApplication.OpenUrl(url, new UIApplicationOpenUrlOptions(), null);
            }
        }));
        presenter.PresentViewController(alert, animated: true, completionHandler: null);
    }

    private static void ShowUnavailableAlert(UIViewController presenter, TaskCompletionSource<string?> tcs)
    {
        var title = Text(MobileLangResourceKind.QrScannerUnavailable);
        var alert = UIAlertController.Create(title, null, UIAlertControllerStyle.Alert);
        alert.AddAction(UIAlertAction.Create(Text(MobileLangResourceKind.QrScannerOk), UIAlertActionStyle.Default, _ => tcs.TrySetResult(null)));
        presenter.PresentViewController(alert, animated: true, completionHandler: null);
    }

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

    private sealed class QrScannerViewController : UIViewController, IAVCaptureMetadataOutputObjectsDelegate
    {
        private readonly TaskCompletionSource<string?> _tcs;
        private readonly DispatchQueue _sessionQueue = new("si.octoterm.octopus.qr-scanner");
        private AVCaptureSession? _session;
        private AVCaptureDevice? _device;
        private AVCaptureVideoPreviewLayer? _previewLayer;
        private CAShapeLayer? _scrimLayer;
        private CAShapeLayer? _cornersLayer;
        private UILabel? _hintLabel;
        private UIButton? _closeButton;
        private UIButton? _torchButton;
        private bool _torchOn;
        private int _completed;

        public QrScannerViewController(TaskCompletionSource<string?> tcs) => _tcs = tcs;

        public override UIStatusBarStyle PreferredStatusBarStyle() => UIStatusBarStyle.LightContent;

        public override void ViewDidLoad()
        {
            base.ViewDidLoad();
            View!.BackgroundColor = UIColor.Black;
            SetupCamera();
            SetupOverlay();
        }

        public override void ViewWillAppear(bool animated)
        {
            base.ViewWillAppear(animated);
            StartSession();
        }

        public override void ViewDidLayoutSubviews()
        {
            base.ViewDidLayoutSubviews();
            LayoutOverlay();
        }

        public override void ViewWillTransitionToSize(CGSize toSize, IUIViewControllerTransitionCoordinator coordinator)
        {
            base.ViewWillTransitionToSize(toSize, coordinator);
            // 180-degree landscape flips (LandscapeLeft <-> LandscapeRight) can preserve Bounds and skip ViewDidLayoutSubviews.
            coordinator.AnimateAlongsideTransition(_ => SyncPreviewOrientation(), _ => LayoutOverlay());
        }

        public override void ViewDidDisappear(bool animated)
        {
            base.ViewDidDisappear(animated);
            StopSession();
            if ((IsBeingDismissed || IsMovingFromParentViewController || PresentingViewController?.IsBeingDismissed == true)
                && Interlocked.Exchange(ref _completed, 1) == 0)
            {
                _tcs.TrySetResult(null);
            }
        }

        private void SetupCamera()
        {
            var device = AVCaptureDevice.GetDefaultDevice(AVMediaTypes.Video);
            if (device is null) return;
            _device = device;

            var session = new AVCaptureSession();
            if (session.CanSetSessionPreset(AVCaptureSession.PresetHigh))
            {
                session.SessionPreset = AVCaptureSession.PresetHigh;
            }

            var input = AVCaptureDeviceInput.FromDevice(device, out var error);
            if (error is not null || input is null || !session.CanAddInput(input))
            {
                return;
            }
            session.AddInput(input);

            var output = new AVCaptureMetadataOutput();
            if (!session.CanAddOutput(output))
            {
                return;
            }
            session.AddOutput(output);
            output.SetDelegate(this, DispatchQueue.MainQueue);
            output.MetadataObjectTypes = AVMetadataObjectType.QRCode;

            var preview = new AVCaptureVideoPreviewLayer(session)
            {
                VideoGravity = AVLayerVideoGravity.ResizeAspectFill,
                Frame = View!.Bounds,
            };
            View.Layer.AddSublayer(preview);

            _session = session;
            _previewLayer = preview;
        }

        private void SetupOverlay()
        {
            var scrim = new CAShapeLayer
            {
                FillRule = CAShapeLayer.FillRuleEvenOdd,
                FillColor = UIColor.Black.ColorWithAlpha(0.56f).CGColor,
            };
            View!.Layer.AddSublayer(scrim);
            _scrimLayer = scrim;

            var corners = new CAShapeLayer
            {
                FillColor = UIColor.Clear.CGColor,
                StrokeColor = UIColor.White.CGColor,
                LineWidth = 3.5f,
                LineCap = CAShapeLayer.CapRound,
                LineJoin = CAShapeLayer.JoinRound,
            };
            View.Layer.AddSublayer(corners);
            _cornersLayer = corners;

            var hint = new UILabel
            {
                Text = Text(MobileLangResourceKind.QrScannerHint),
                TextColor = UIColor.White,
                Font = UIFont.SystemFontOfSize(15, UIFontWeight.Medium)!,
                TextAlignment = UITextAlignment.Center,
                Lines = 3,
            };
            View.AddSubview(hint);
            _hintLabel = hint;

            var closeTitle = Text(MobileLangResourceKind.Cancel);
            var close = CreateTopPillButton(closeTitle, active: false);
            close.AccessibilityLabel = closeTitle;
            close.TouchUpInside += (_, _) => Finish(null);
            View.AddSubview(close);
            _closeButton = close;

            if (_device is { HasTorch: true })
            {
                var torchTitle = Text(MobileLangResourceKind.QrScannerTorchOff);
                var torch = CreateTopPillButton(torchTitle, active: false);
                torch.AccessibilityLabel = torchTitle;
                torch.TouchUpInside += (_, _) => ToggleTorch();
                View.AddSubview(torch);
                _torchButton = torch;
            }
        }

        private static UIButton CreateTopPillButton(string title, bool active)
        {
            var button = new UIButton(UIButtonType.System);
            button.SetTitle(title, UIControlState.Normal);
            button.TitleLabel!.Font = UIFont.SystemFontOfSize(15, UIFontWeight.Semibold)!;
            button.Layer.CornerRadius = 22;
            button.Layer.MasksToBounds = true;
            ApplyTopPillStyle(button, active);
            return button;
        }

        private static void ApplyTopPillStyle(UIButton button, bool active)
        {
            button.SetTitleColor(active ? UIColor.Black : UIColor.White, UIControlState.Normal);
            button.BackgroundColor = active
                ? UIColor.FromRGBA(250, 204, 21, 235)
                : UIColor.Black.ColorWithAlpha(0.55f);
        }

        private void LayoutOverlay()
        {
            var bounds = View!.Bounds;
            _previewLayer?.Frame = bounds;
            SyncPreviewOrientation();

            var insets = View.SafeAreaInsets;
            var safeW = Math.Max(120.0, bounds.Width - insets.Left - insets.Right);
            var safeH = Math.Max(120.0, bounds.Height - insets.Top - insets.Bottom);
            var side = Math.Min(Math.Min(safeW, safeH) * 0.68, 280.0);
            var frameRect = new CGRect(
                insets.Left + (safeW - side) / 2.0,
                insets.Top + (safeH - side) / 2.0 - 16.0,
                side,
                side);

            if (_scrimLayer is not null)
            {
                var full = UIBezierPath.FromRect(bounds);
                var cutout = UIBezierPath.FromRoundedRect(frameRect, 16);
                full.AppendPath(cutout);
                _scrimLayer.Frame = bounds;
                _scrimLayer.Path = full.CGPath;
            }

            if (_cornersLayer is not null)
            {
                var path = new UIBezierPath();
                const double arm = 24.0;
                // Top-left
                path.MoveTo(new CGPoint(frameRect.GetMinX(), frameRect.GetMinY() + arm));
                path.AddLineTo(new CGPoint(frameRect.GetMinX(), frameRect.GetMinY()));
                path.AddLineTo(new CGPoint(frameRect.GetMinX() + arm, frameRect.GetMinY()));
                // Top-right
                path.MoveTo(new CGPoint(frameRect.GetMaxX() - arm, frameRect.GetMinY()));
                path.AddLineTo(new CGPoint(frameRect.GetMaxX(), frameRect.GetMinY()));
                path.AddLineTo(new CGPoint(frameRect.GetMaxX(), frameRect.GetMinY() + arm));
                // Bottom-left
                path.MoveTo(new CGPoint(frameRect.GetMinX(), frameRect.GetMaxY() - arm));
                path.AddLineTo(new CGPoint(frameRect.GetMinX(), frameRect.GetMaxY()));
                path.AddLineTo(new CGPoint(frameRect.GetMinX() + arm, frameRect.GetMaxY()));
                // Bottom-right
                path.MoveTo(new CGPoint(frameRect.GetMaxX() - arm, frameRect.GetMaxY()));
                path.AddLineTo(new CGPoint(frameRect.GetMaxX(), frameRect.GetMaxY()));
                path.AddLineTo(new CGPoint(frameRect.GetMaxX(), frameRect.GetMaxY() - arm));
                _cornersLayer.Frame = bounds;
                _cornersLayer.Path = path.CGPath;
            }

            const double buttonHeight = 44.0;
            var topInset = insets.Top + 12.0;
            if (_closeButton is not null)
            {
                var closeW = Math.Max(76.0, Math.Ceiling(_closeButton.SizeThatFits(new CGSize(200, buttonHeight)).Width) + 28.0);
                _closeButton.Frame = new CGRect(insets.Left + 16.0, topInset, closeW, buttonHeight);
            }
            if (_torchButton is not null)
            {
                var torchW = Math.Max(84.0, Math.Ceiling(_torchButton.SizeThatFits(new CGSize(220, buttonHeight)).Width) + 28.0);
                _torchButton.Frame = new CGRect(bounds.Width - insets.Right - 16.0 - torchW, topInset, torchW, buttonHeight);
            }
            var hintTop = Math.Min(frameRect.GetMaxY() + 20.0, bounds.Height - insets.Bottom - 60.0);
            _hintLabel?.Frame = new CGRect(insets.Left + 24.0, hintTop, Math.Max(120.0, safeW - 48.0), 56.0);
        }

        private void SyncPreviewOrientation()
        {
            var connection = _previewLayer?.Connection;
            if (connection is null) return;
            var windowScene = View?.Window?.WindowScene;
            UIInterfaceOrientation orientation;
            if (windowScene is null)
            {
                orientation = UIInterfaceOrientation.Portrait;
            }
            else if (OperatingSystem.IsIOSVersionAtLeast(26))
            {
                orientation = windowScene.EffectiveGeometry.InterfaceOrientation;
            }
            else
            {
#pragma warning disable CA1422 // iOS 15–25 fallback; iOS 26+ uses EffectiveGeometry.InterfaceOrientation above.
                orientation = windowScene.InterfaceOrientation;
#pragma warning restore CA1422
            }
            if (OperatingSystem.IsIOSVersionAtLeast(17))
            {
                var angle = orientation switch
                {
                    UIInterfaceOrientation.LandscapeLeft => 180.0,
                    UIInterfaceOrientation.LandscapeRight => 0.0,
                    UIInterfaceOrientation.PortraitUpsideDown => 270.0,
                    _ => 90.0,
                };
                if (connection.IsVideoRotationAngleSupported((System.Runtime.InteropServices.NFloat)angle))
                {
                    connection.VideoRotationAngle = (System.Runtime.InteropServices.NFloat)angle;
                }
            }
            else
            {
#pragma warning disable CA1422 // iOS 15–16 fallback; iOS 17+ uses VideoRotationAngle above.
                if (connection.SupportsVideoOrientation)
                {
                    connection.VideoOrientation = orientation switch
                    {
                        UIInterfaceOrientation.LandscapeLeft => AVCaptureVideoOrientation.LandscapeLeft,
                        UIInterfaceOrientation.LandscapeRight => AVCaptureVideoOrientation.LandscapeRight,
                        UIInterfaceOrientation.PortraitUpsideDown => AVCaptureVideoOrientation.PortraitUpsideDown,
                        _ => AVCaptureVideoOrientation.Portrait,
                    };
                }
#pragma warning restore CA1422
            }
        }

        private void ToggleTorch()
        {
            if (_device is not { HasTorch: true } device) return;
            if (!device.LockForConfiguration(out _)) return;
            try
            {
                _torchOn = !_torchOn;
                device.TorchMode = _torchOn ? AVCaptureTorchMode.On : AVCaptureTorchMode.Off;
                if (_torchButton is not null)
                {
                    var label = Text(_torchOn ? MobileLangResourceKind.QrScannerTorchOn : MobileLangResourceKind.QrScannerTorchOff);
                    _torchButton.SetTitle(label, UIControlState.Normal);
                    _torchButton.AccessibilityLabel = label;
                    ApplyTopPillStyle(_torchButton, active: _torchOn);
                    LayoutOverlay();
                }
            }
            finally
            {
                device.UnlockForConfiguration();
            }
        }

        private void StartSession()
        {
            if (_session is not { } session) return;
            _sessionQueue.DispatchAsync(() =>
            {
                if (!session.Running) session.StartRunning();
            });
        }

        private void StopSession()
        {
            if (_session is not { } session) return;
            _sessionQueue.DispatchAsync(() =>
            {
                if (session.Running) session.StopRunning();
            });
        }

        [Export("captureOutput:didOutputMetadataObjects:fromConnection:")]
        public void DidOutputMetadataObjects(AVCaptureMetadataOutput captureOutput, AVMetadataObject[] metadataObjects, AVCaptureConnection connection)
        {
            if (Volatile.Read(ref _completed) != 0) return;
            foreach (var obj in metadataObjects)
            {
                if (obj is AVMetadataMachineReadableCodeObject { StringValue: { Length: > 0 } value })
                {
                    var feedback = new UINotificationFeedbackGenerator();
                    feedback.NotificationOccurred(UINotificationFeedbackType.Success);
                    Finish(value);
                    return;
                }
            }
        }

        private void Finish(string? result)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            StopSession();
            DismissViewController(animated: true, () => _tcs.TrySetResult(result));
        }
    }
}
