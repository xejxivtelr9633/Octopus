using System.Globalization;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.Svg;

namespace Octopus.App.Plugins;

/// <summary>Event sink connecting declarative plugin UI nodes to a plugin runtime host.</summary>
public interface IAwPluginUiEventSink
{
    void Fire(string handlerId, JsonArray args);

    void ExecuteCommand(string commandId, JsonArray args);

    Task<string?> PickPathAsync(bool folder, string? title);
}

/// <summary>Zero-reflection typed JSON property readers for plugin declarative UI trees.</summary>
public static class AwPluginUiProps
{
    public static string? Str(JsonObject props, string name) =>
        props[name] is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    public static double? Num(JsonObject props, string name)
    {
        if (props[name] is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<double>(out var d) && double.IsFinite(d))
        {
            return d;
        }

        if (value.TryGetValue<long>(out var l))
        {
            return l;
        }

        if (value.TryGetValue<int>(out var i))
        {
            return i;
        }

        return null;
    }

    public static bool? Bool(JsonObject props, string name) =>
        props[name] is JsonValue value && value.TryGetValue<bool>(out var b) ? b : null;

    public static JsonArray? Arr(JsonObject props, string name) =>
        props[name] as JsonArray;

    public static string? Handler(JsonObject props, string name) =>
        props[name] is JsonObject obj && obj["$h"] is JsonValue v && v.TryGetValue<string>(out var id)
            ? id
            : null;

    public static int SpacePx(double level) => (int)Math.Round(Math.Clamp(level, 0, 12) * 4);

    /// <summary>
    /// Reads a spacing value in host 4px steps: either a single number (<c>2</c> -> <c>8px</c>),
    /// a 2-element <c>[vertical, horizontal]</c> array, or a 4-element <c>[top, right, bottom, left]</c> array.
    /// </summary>
    public static string? SpacingCss(JsonObject props, string name)
    {
        if (Num(props, name) is { } single)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{SpacePx(single)}px");
        }

        if (Arr(props, name) is not { Count: > 0 } arr)
        {
            return null;
        }

        static int ReadStep(JsonNode? node)
        {
            if (node is not JsonValue v)
            {
                return 0;
            }

            if (v.TryGetValue<double>(out var d) && double.IsFinite(d))
            {
                return SpacePx(d);
            }

            if (v.TryGetValue<long>(out var l))
            {
                return SpacePx(l);
            }

            if (v.TryGetValue<int>(out var i))
            {
                return SpacePx(i);
            }

            return 0;
        }

        if (arr.Count == 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ReadStep(arr[0])}px");
        }

        if (arr.Count == 2)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ReadStep(arr[0])}px {ReadStep(arr[1])}px");
        }

        if (arr.Count == 3)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ReadStep(arr[0])}px {ReadStep(arr[1])}px {ReadStep(arr[2])}px");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{ReadStep(arr[0])}px {ReadStep(arr[1])}px {ReadStep(arr[2])}px {ReadStep(arr[3])}px");
    }
}

/// <summary>Zero-reflection static lookup from plugin icon names (with or without <c>lucide:</c> prefix) to <see cref="ArcIcons"/> SVG documents.</summary>
public static class AwPluginIconCatalog
{
    public static SvgDocument Resolve(string? name)
    {
        var key = (name ?? string.Empty).Trim();
        if (key.StartsWith("lucide:", StringComparison.OrdinalIgnoreCase))
        {
            key = key["lucide:".Length..].Trim();
        }

        return key.ToLowerInvariant() switch
        {
            "activity" => ArcIcons.Activity,
            "alert" or "triangle-alert" or "alert-triangle" or "warning" => ArcIcons.TriangleAlert,
            "archive" => ArcIcons.Archive,
            "arrow-down" => ArcIcons.ArrowDown,
            "arrow-down-up" => ArcIcons.ArrowDownUp,
            "arrow-down-wide-narrow" => ArcIcons.ArrowDownWideNarrow,
            "arrow-left" => ArcIcons.ArrowLeft,
            "arrow-right" => ArcIcons.ArrowRight,
            "arrow-up" => ArcIcons.ArrowUp,
            "arrow-up-down" => ArcIcons.ArrowUpDown,
            "arrow-up-from-line" => ArcIcons.ArrowUpFromLine,
            "arrow-up-narrow-wide" => ArcIcons.ArrowUpNarrowWide,
            "arrow-up-right" => ArcIcons.ArrowUpRight,
            "at-sign" => ArcIcons.AtSign,
            "ban" => ArcIcons.Ban,
            "bar-chart" or "bar-chart-2" or "bar-chart-3" or "chart-bar" or "chart-column" => ArcIcons.ChartBar,
            "battery" => ArcIcons.Battery,
            "bell" => ArcIcons.Bell,
            "bell-off" => ArcIcons.BellOff,
            "book-open" => ArcIcons.BookOpen,
            "bookmark" => ArcIcons.Bookmark,
            "box" => ArcIcons.Box,
            "brain" => ArcIcons.Brain,
            "bug" => ArcIcons.Bug,
            "calculator" => ArcIcons.Hash,
            "calendar" => ArcIcons.Calendar,
            "calendar-check" => ArcIcons.CalendarCheck,
            "calendar-days" => ArcIcons.CalendarDays,
            "calendar-range" => ArcIcons.CalendarRange,
            "camera" => ArcIcons.Camera,
            "chart-line" or "line-chart" => ArcIcons.ChartLine,
            "chart-pie" or "pie-chart" => ArcIcons.ChartPie,
            "check" => ArcIcons.Check,
            "check-check" => ArcIcons.CheckCheck,
            "chevron-down" => ArcIcons.ChevronDown,
            "chevron-left" => ArcIcons.ChevronLeft,
            "chevron-right" => ArcIcons.ChevronRight,
            "chevron-up" => ArcIcons.ChevronUp,
            "chevrons-down-up" => ArcIcons.ChevronsDownUp,
            "chevrons-left" => ArcIcons.ChevronsLeft,
            "chevrons-right" => ArcIcons.ChevronsRight,
            "chevrons-up-down" => ArcIcons.ChevronsUpDown,
            "circle" => ArcIcons.Circle,
            "circle-alert" or "alert-circle" => ArcIcons.CircleAlert,
            "circle-check" or "check-circle" or "success" => ArcIcons.CircleCheck,
            "circle-dot" => ArcIcons.CircleDot,
            "circle-help" or "help-circle" => ArcIcons.CircleHelp,
            "circle-minus" => ArcIcons.CircleMinus,
            "circle-plus" => ArcIcons.CirclePlus,
            "circle-x" or "x-circle" or "error" => ArcIcons.CircleX,
            "clipboard-paste" => ArcIcons.ClipboardPaste,
            "clock" => ArcIcons.Clock,
            "clock-3" => ArcIcons.Clock3,
            "cloud" => ArcIcons.Cloud,
            "cloud-upload" => ArcIcons.CloudUpload,
            "code" => ArcIcons.Code,
            "columns-2" => ArcIcons.Columns2,
            "command" => ArcIcons.Command,
            "cookie" => ArcIcons.Cookie,
            "copy" => ArcIcons.Copy,
            "copy-check" => ArcIcons.CopyCheck,
            "cpu" => ArcIcons.Cpu,
            "credit-card" => ArcIcons.CreditCard,
            "database" => ArcIcons.Database,
            "dollar-sign" => ArcIcons.DollarSign,
            "download" => ArcIcons.Download,
            "ellipsis" or "more-horizontal" => ArcIcons.Ellipsis,
            "ellipsis-vertical" or "more-vertical" => ArcIcons.EllipsisVertical,
            "eraser" => ArcIcons.Eraser,
            "euro" => ArcIcons.Euro,
            "expand" => ArcIcons.Expand,
            "external-link" => ArcIcons.ExternalLink,
            "eye" => ArcIcons.Eye,
            "eye-off" => ArcIcons.EyeOff,
            "file" => ArcIcons.File,
            "file-archive" => ArcIcons.FileArchive,
            "file-code" => ArcIcons.FileCode,
            "file-code-2" => ArcIcons.FileCode2,
            "file-image" => ArcIcons.FileImage,
            "file-play" => ArcIcons.FilePlay,
            "file-plus" => ArcIcons.FilePlus,
            "file-spreadsheet" => ArcIcons.FileSpreadsheet,
            "file-text" or "receipt" or "receipt-text" => ArcIcons.FileText,
            "filter" => ArcIcons.Filter,
            "filter-x" => ArcIcons.FilterX,
            "fingerprint" => ArcIcons.Fingerprint,
            "flag" => ArcIcons.Flag,
            "folder" => ArcIcons.Folder,
            "folder-open" => ArcIcons.FolderOpen,
            "gauge" => ArcIcons.Gauge,
            "git-branch" => ArcIcons.GitBranch,
            "git-compare" or "git-compare-arrows" => ArcIcons.GitCompareArrows,
            "globe" => ArcIcons.Globe,
            "grip-horizontal" => ArcIcons.GripHorizontal,
            "grip-vertical" => ArcIcons.GripVertical,
            "hash" => ArcIcons.Hash,
            "heart" => ArcIcons.Heart,
            "home" or "house" => ArcIcons.House,
            "hourglass" => ArcIcons.Hourglass,
            "image" => ArcIcons.Image,
            "inbox" => ArcIcons.Inbox,
            "info" => ArcIcons.Info,
            "key" => ArcIcons.Key,
            "keyboard" => ArcIcons.Keyboard,
            "languages" => ArcIcons.Languages,
            "laptop" => ArcIcons.Laptop,
            "layers" => ArcIcons.Layers,
            "layers-3" => ArcIcons.Layers3,
            "layout-grid" => ArcIcons.LayoutGrid,
            "layout-template" => ArcIcons.LayoutTemplate,
            "lightbulb" => ArcIcons.Lightbulb,
            "link" => ArcIcons.Link,
            "link-2" => ArcIcons.Link2,
            "list" => ArcIcons.List,
            "list-checks" => ArcIcons.ListChecks,
            "list-filter" => ArcIcons.ListFilter,
            "list-ordered" => ArcIcons.ListOrdered,
            "list-todo" => ArcIcons.ListTodo,
            "loader" or "loader-circle" => ArcIcons.LoaderCircle,
            "lock" => ArcIcons.Lock,
            "lock-open" => ArcIcons.LockOpen,
            "log-out" => ArcIcons.LogOut,
            "mail" => ArcIcons.Mail,
            "maximize-2" => ArcIcons.Maximize2,
            "menu" => ArcIcons.Menu,
            "message" or "message-square" => ArcIcons.MessageSquare,
            "message-circle" => ArcIcons.MessageCircle,
            "mic" => ArcIcons.Mic,
            "minimize-2" => ArcIcons.Minimize2,
            "minus" => ArcIcons.Minus,
            "monitor" => ArcIcons.Monitor,
            "moon" => ArcIcons.Moon,
            "move" => ArcIcons.Move,
            "music" => ArcIcons.Music,
            "package" => ArcIcons.Package,
            "palette" => ArcIcons.Palette,
            "panel-left" => ArcIcons.PanelLeft,
            "panel-right" => ArcIcons.PanelRight,
            "panel-right-close" => ArcIcons.PanelRightClose,
            "paperclip" => ArcIcons.Paperclip,
            "pause" => ArcIcons.Pause,
            "pen-line" => ArcIcons.PenLine,
            "pencil" or "edit" => ArcIcons.Pencil,
            "percent" => ArcIcons.Percent,
            "phone" => ArcIcons.Phone,
            "pin" => ArcIcons.Pin,
            "play" => ArcIcons.Play,
            "plus" => ArcIcons.Plus,
            "quote" => ArcIcons.Quote,
            "redo-2" => ArcIcons.Redo2,
            "refresh" or "refresh-cw" => ArcIcons.RefreshCw,
            "reply" => ArcIcons.Reply,
            "rotate-ccw" => ArcIcons.RotateCcw,
            "rotate-cw" => ArcIcons.RotateCw,
            "rows-2" => ArcIcons.Rows2,
            "search" => ArcIcons.Search,
            "send" => ArcIcons.Send,
            "send-horizontal" => ArcIcons.SendHorizontal,
            "server" => ArcIcons.Server,
            "settings" => ArcIcons.Settings,
            "share" => ArcIcons.Share,
            "share-2" => ArcIcons.Share2,
            "shield" => ArcIcons.Shield,
            "shield-check" => ArcIcons.ShieldCheck,
            "shopping-bag" => ArcIcons.ShoppingBag,
            "shrink" => ArcIcons.Shrink,
            "sliders" or "sliders-horizontal" => ArcIcons.SlidersHorizontal,
            "smartphone" => ArcIcons.Smartphone,
            "smile" => ArcIcons.Smile,
            "sparkles" => ArcIcons.Sparkles,
            "square" => ArcIcons.Square,
            "square-code" => ArcIcons.SquareCode,
            "square-pen" => ArcIcons.SquarePen,
            "star" => ArcIcons.Star,
            "sun" => ArcIcons.Sun,
            "sun-moon" => ArcIcons.SunMoon,
            "table" => ArcIcons.Table,
            "tag" => ArcIcons.Tag,
            "terminal" => ArcIcons.Terminal,
            "thumbs-down" => ArcIcons.ThumbsDown,
            "thumbs-up" => ArcIcons.ThumbsUp,
            "timer" => ArcIcons.Timer,
            "trash" or "trash-2" => ArcIcons.Trash2,
            "trending-down" => ArcIcons.TrendingDown,
            "trending-up" => ArcIcons.TrendingUp,
            "trophy" => ArcIcons.Trophy,
            "type" => ArcIcons.Type,
            "undo-2" => ArcIcons.Undo2,
            "unlink" => ArcIcons.Unlink,
            "upload" => ArcIcons.Upload,
            "user" => ArcIcons.User,
            "users" => ArcIcons.Users,
            "volume-2" => ArcIcons.Volume2,
            "wifi" => ArcIcons.Wifi,
            "wrench" => ArcIcons.Wrench,
            "x" or "close" => ArcIcons.X,
            "zap" => ArcIcons.Zap,
            "zoom-in" => ArcIcons.ZoomIn,
            "zoom-out" => ArcIcons.ZoomOut,
            _ => ArcIcons.Package,
        };
    }
}
