namespace Octopus.Remote.Protocol;

/// <summary>Snapshot of the cloud host's lightweight desktop environment (XFCE4 + Xvnc + Chromium).</summary>
public sealed class DesktopStatusMessage
{
    /// <summary>True when this host ships the cloud desktop stack (Xvnc / XFCE4 / Chromium).</summary>
    public bool Supported { get; set; }

    /// <summary>True when the active subscription/account override entitles this machine to use remote desktop.</summary>
    public bool Entitled { get; set; }

    /// <summary>True when the Xvnc server is running and accepting RFB connections.</summary>
    public bool Running { get; set; }

    /// <summary>True when the built-in visible Chromium instance is running (with CDP on 127.0.0.1:9222).</summary>
    public bool ChromeRunning { get; set; }

    /// <summary>Current framebuffer width in pixels.</summary>
    public int Width { get; set; }

    /// <summary>Current framebuffer height in pixels.</summary>
    public int Height { get; set; }

    /// <summary>Machine-readable reason when unavailable or not entitled (e.g. <c>desktop_not_entitled</c>).</summary>
    public string? Reason { get; set; }
}

/// <summary>Ensures the lightweight desktop environment (and optionally Chromium) is started on the host.</summary>
public sealed class DesktopEnsureMessage
{
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 800;
    public bool LaunchChrome { get; set; } = true;
    public string? InitialUrl { get; set; }
}

/// <summary>Opens a bidirectional binary desktop stream (ODP v2 or RFB 3.8) bridged over <see cref="Channel"/>.</summary>
public sealed class DesktopAttachMessage
{
    public uint Channel { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 800;
    public bool LaunchChrome { get; set; } = true;
    public string? InitialUrl { get; set; }

    /// <summary>Preferred wire protocol (<c>"odp2"</c> for RDP-inspired tile cache/DVC or <c>"rfb"</c>); host falls back to <c>"rfb"</c> if unsupported.</summary>
    public string? PreferredProtocol { get; set; }
}

/// <summary>Confirmation of a newly attached encrypted desktop stream.</summary>
public sealed class DesktopAttachResultMessage
{
    public string SessionId { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool ChromeRunning { get; set; }

    /// <summary>Negotiated wire protocol (<c>"odp2"</c> or <c>"rfb"</c>; null/empty from older hosts implies <c>"rfb"</c>).</summary>
    public string? Protocol { get; set; }
}

/// <summary>Detaches an active RFB desktop stream on the host without necessarily stopping the desktop environment.</summary>
public sealed class DesktopDetachMessage
{
    public string SessionId { get; set; } = "";
}

/// <summary>Opens or focuses a URL in the host's built-in visible Chromium browser.</summary>
public sealed class DesktopOpenUrlMessage
{
    public string Url { get; set; } = "";
}
