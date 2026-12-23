using AwAUI.UI;

namespace Octopus.Mobile.Common;

/// <summary>
/// Registers the mobile Arc stylesheet into <see cref="AppStyleSheets"/>.
/// Includes explicit layout guards for issue #410 so stretched mobile buttons inside 2-column grids
/// keep full inner width and never clip or collapse their labels after a narrow/zero-width measure pass.
/// </summary>
public static class MobileThemeStyles
{
    public const string SourceName = "octopus:mobile/styles.css";

    private const string Css = """
        .mob-shell {
            display: flex;
            flex-direction: column;
            width: 100%;
            height: 100%;
            background-color: var(--arc-background);
            color: var(--arc-foreground);
            font-family: var(--arc-font-body);
        }

        /* Shell-level status-bar spacer avoids AwAUI flex-column negative-Y padding-top layout on Page headers,
           so clear Page's own top padding to prevent double inset. */
        .mob-safe-top-spacer {
            width: 100%;
            flex-shrink: 0;
            background-color: var(--arc-background);
        }

        .mob-shell-content {
            display: flex;
            flex-direction: column;
            flex: 1 1 0;
            min-height: 0;
            width: 100%;
            overflow: hidden;
        }

        .mob-shell [data-slot="arc-mobile-page-header"],
        .mob-shell [data-slot="arc-mobile-page-body"] {
            padding-top: 0 !important;
        }

        .mob-shell [data-slot="arc-mobile-page-body"] {
            overflow-x: hidden !important;
            min-width: 0;
        }

        /* ==================== Floating Liquid Glass Header ==================== */
        .mob-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            padding: 10px 16px;
            gap: 10px;
            background-color: var(--arc-background);
        }

        .mob-header-titles {
            display: flex;
            flex-direction: column;
            gap: 1px;
            min-width: 0;
            flex: 1;
        }

        .mob-header-title {
            font-size: 22px;
            font-weight: 700;
            letter-spacing: -0.02em;
            line-height: 1.25;
            color: var(--arc-foreground);
        }

        .mob-header-subtitle {
            font-size: 12px;
            line-height: 1.3;
            color: var(--arc-text-secondary);
        }

        .mob-header-actions {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 8px;
            flex-shrink: 0;
        }

        .mob-glass-btn {
            display: inline-flex;
            align-items: center;
            justify-content: center;
            width: 38px;
            height: 38px;
            min-width: 38px;
            min-height: 38px;
            border-radius: 9999px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            color: var(--arc-foreground);
            cursor: pointer;
            padding: 0;
            outline: none;
            position: relative;
        }

        .mob-glass-btn-accent {
            background-color: var(--arc-accent-subtle);
            border: 1px solid var(--arc-accent-subtle);
            color: var(--arc-accent);
        }

        .mob-glass-btn:disabled {
            opacity: 0.45;
        }

        .mob-glass-badge {
            position: absolute;
            top: -3px;
            right: -3px;
            min-width: 17px;
            height: 17px;
            padding: 0 4px;
            border-radius: 9999px;
            background-color: var(--arc-danger);
            color: #FFFFFF;
            font-size: 10px;
            font-weight: 700;
            display: flex;
            align-items: center;
            justify-content: center;
            line-height: 1;
        }

        /* Guard: Page.Overlay sets pointer-events: none; re-enable events on modal overlays so backdrop/sheet clicks work. */
        .mob-overlay-interactive,
        [data-slot="arc-mobile-sheet"],
        [data-slot="arc-mobile-action-sheet"],
        [data-slot="arc-mobile-dialog"],
        [data-slot="arc-mobile-modal-page"] {
            pointer-events: auto;
        }

        /* ==================== Page Body & Aligned Inset Surfaces ==================== */
        .mob-body {
            display: flex;
            flex-direction: column;
            flex-shrink: 0;
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            padding: 8px 16px 24px 16px;
            gap: 14px;
        }

        .mob-body-tabbed {
            padding-bottom: 104px;
        }

        .mob-compact .mob-body {
            padding: 6px 12px 20px 12px;
            gap: 10px;
        }

        .mob-compact .mob-body-tabbed {
            padding-bottom: 96px;
        }

        /* Remove ListGroup's extra px-4 inside .mob-body so cards and list groups align at 16px. */
        .mob-list-group {
            padding-left: 0 !important;
            padding-right: 0 !important;
        }

        /* ==================== Session rows: delegated sessions and where a session comes from ==================== */
        .mob-session-row {
            width: 100%;
            min-width: 0;
        }

        .mob-session-row.child {
            box-sizing: border-box;
            padding-left: 24px;
        }

        .mob-session-row.child > * {
            border-left: 2px solid var(--arc-border-strong);
        }

        /* Same type as ListItem's own title and description. */
        .mob-session-body {
            display: flex;
            flex-direction: column;
            gap: 2px;
            min-width: 0;
        }

        .mob-session-title,
        .mob-session-description {
            line-height: 1.375;
            min-width: 0;
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
        }

        .mob-session-title {
            font-size: 15px;
            font-weight: 500;
            color: var(--arc-foreground);
        }

        .mob-session-description {
            font-size: 13px;
            color: var(--arc-text-secondary);
        }

        .mob-session-origin {
            font-size: 12px;
            line-height: 1.35;
            color: var(--arc-accent);
            white-space: nowrap;
            overflow: hidden;
            text-overflow: ellipsis;
            min-width: 0;
        }

        .mob-session-device {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            align-self: flex-start;
            gap: 3px;
            max-width: 140px;
            padding: 1px 5px;
            border-radius: 5px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
            font-size: 10.5px;
            font-weight: 600;
        }

        .mob-session-children {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            gap: 3px;
            height: 28px;
            padding: 0 8px;
            border-radius: 9999px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-secondary);
            font-size: 12px;
            font-weight: 600;
        }

        .mob-card {
            display: flex;
            flex-direction: column;
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            padding: 16px;
            gap: 12px;
            border-radius: 16px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
        }

        .mob-compact .mob-card {
            padding: 12px;
            border-radius: 14px;
            gap: 10px;
        }

        .mob-card-title {
            font-size: 15px;
            font-weight: 600;
            line-height: 1.35;
            color: var(--arc-foreground);
            min-width: 0;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        .mob-card-muted {
            font-size: 13px;
            line-height: 1.4;
            color: var(--arc-text-secondary);
            min-width: 0;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        /* ==================== Floating Liquid Glass Bottom Tab Bar (AwA.Arc.Special.GlassTabBar) ==================== */
        .mob-dock-shell {
            position: absolute;
            left: 0;
            right: 0;
            bottom: 0;
            z-index: 30;
            display: flex;
            flex-direction: column;
            align-items: stretch;
            padding: 0 14px 10px 14px;
            pointer-events: none;
        }

        .mob-glass-tabbar {
            display: flex !important;
            width: 100%;
            pointer-events: auto;
        }

        /* Disable CSS color transitions inside GlassTabBar so active icon/label colors snap
           immediately on frame 0 instead of stalling at t=0 when idle frames are not pumped. */
        .mob-glass-tabbar [data-slot="arc-glass-tab-bar-tab"],
        .mob-glass-tabbar [data-slot="arc-glass-tab-bar-label"],
        .mob-glass-tabbar svg {
            transition: none !important;
        }

        /* ==================== Floating Quick Dispatch Capsule FAB ==================== */
        .mob-fab-wrap {
            position: absolute;
            right: 16px;
            bottom: 82px;
            z-index: 32;
            pointer-events: auto;
        }

        .mob-fab-btn {
            display: inline-flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            gap: 6px;
            min-height: 44px;
            padding: 10px 16px;
            border-radius: 9999px;
            border: 0;
            background-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
            font-size: 13.5px;
            font-weight: 600;
            cursor: pointer;
            outline: none;
        }

        /* ==================== Me Tab Profile, Wallet & 2x2 Quick Modules ==================== */
        .mob-avatar-circle {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 46px;
            height: 46px;
            min-width: 46px;
            border-radius: 9999px;
            background-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
            font-size: 18px;
            font-weight: 700;
        }

        .mob-wallet-icon {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 40px;
            height: 40px;
            min-width: 40px;
            border-radius: 12px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-accent);
        }

        .mob-wallet-balance {
            font-size: 18px;
            font-weight: 700;
            color: var(--arc-accent);
            line-height: 1.2;
        }

        .mob-wallet-tap-area {
            display: flex;
            flex-direction: column;
            align-items: flex-start;
            flex: 1 1 0;
            min-width: 0;
            gap: 2px;
            padding: 0;
            border: 0;
            background-color: transparent;
            text-align: left;
            cursor: pointer;
            outline: none;
        }

        .mob-me-grid-row {
            display: flex;
            flex-direction: row;
            width: 100%;
            gap: 10px;
            align-items: stretch;
        }

        .mob-me-tile {
            display: flex;
            flex-direction: column;
            flex: 1 1 0;
            min-width: 0;
            padding: 13px 14px;
            gap: 8px;
            border-radius: 16px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            text-align: left;
            align-items: flex-start;
            cursor: pointer;
            outline: none;
        }

        .mob-me-tile-icon {
            display: flex;
            align-items: center;
            justify-content: center;
            width: 34px;
            height: 34px;
            border-radius: 10px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
        }

        .mob-me-tile-title {
            font-size: 14px;
            font-weight: 600;
            color: var(--arc-foreground);
            line-height: 1.3;
        }

        .mob-me-tile-hint {
            font-size: 11.5px;
            color: var(--arc-text-secondary);
            line-height: 1.3;
        }

        /* ==================== Brand Welcome Tile ==================== */
        .mob-brand-tile {
            display: flex;
            align-items: center;
            justify-content: center;
            border-radius: 18px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
        }

        .mob-welcome-wrap {
            display: flex;
            flex-direction: column;
            flex-shrink: 0;
            width: 100%;
            max-width: 420px;
            margin-left: auto;
            margin-right: auto;
            padding: 36px 20px 28px 20px;
            gap: 20px;
        }

        .mob-welcome-hero {
            display: flex;
            flex-direction: column;
            align-items: center;
            text-align: center;
            gap: 12px;
        }

        .mob-welcome-title {
            font-size: 26px;
            font-weight: 700;
            letter-spacing: -0.02em;
            color: var(--arc-foreground);
        }

        /* ==================== Settings Vertical Cell Stack ==================== */
        .mob-setting-stack {
            display: flex;
            flex-direction: column;
            width: 100%;
            gap: 10px;
            padding: 4px 0;
        }

        .mob-setting-header {
            display: flex;
            flex-direction: column;
            gap: 2px;
        }

        .mob-setting-title {
            font-size: 14px;
            font-weight: 600;
            color: var(--arc-foreground);
        }

        .mob-setting-hint {
            font-size: 12.5px;
            line-height: 1.4;
            color: var(--arc-text-secondary);
        }

        /* ==================== Pills & Badges ==================== */
        .mob-pill {
            display: inline-flex;
            align-items: center;
            padding: 3px 9px;
            border-radius: 9999px;
            font-size: 11.5px;
            font-weight: 600;
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-secondary);
            white-space: nowrap;
            flex-shrink: 0;
        }

        .mob-pill-success {
            background-color: var(--arc-success-subtle);
            color: var(--arc-success);
        }

        .mob-pill-warning {
            background-color: var(--arc-warning-subtle);
            color: var(--arc-warning);
        }

        .mob-pill-danger {
            background-color: var(--arc-danger-subtle);
            color: var(--arc-danger);
        }

        .mob-pill-accent {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
        }

        /* Issue #410 guard: 2-column button grid and full-width touch buttons never clip labels on narrow measure. */
        .mob-btn-row-2col {
            display: flex;
            flex-direction: row;
            width: 100%;
            gap: 10px;
            align-items: stretch;
        }

        .mob-btn-col {
            display: flex;
            flex-direction: column;
            flex: 1 1 0;
            min-width: 0;
            align-items: stretch;
        }

        .mob-btn-stretch {
            width: 100%;
            min-height: 44px;
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            text-align: center;
            white-space: nowrap;
        }

        .mob-section-title {
            font-size: 12px;
            font-weight: 600;
            color: var(--arc-text-secondary);
            padding: 0 4px;
        }

        .mob-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            gap: 12px;
            min-width: 0;
        }

        .mob-col {
            display: flex;
            flex-direction: column;
            gap: 3px;
            min-width: 0;
            flex: 1;
        }

        .mob-user-bubble {
            align-self: flex-end;
            max-width: 86%;
            min-width: 0;
            box-sizing: border-box;
            padding: 10px 14px;
            border-radius: 16px 16px 4px 16px;
            background-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
            white-space: pre-wrap;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        .mob-assistant-block {
            display: flex;
            flex-direction: column;
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            gap: 8px;
            padding: 8px 4px;
        }

        .mob-markdown {
            display: block;
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            overflow-x: hidden;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        .mob-step-row {
            display: flex;
            flex-direction: row;
            align-items: flex-start;
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            gap: 6px;
            padding: 5px 9px;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            font-size: var(--arc-type-xs);
            color: var(--arc-text-secondary);
            overflow: hidden;
        }

        .mob-step-verb {
            font-weight: 600;
            flex-shrink: 0;
        }

        .mob-step-target {
            flex: 1 1 0;
            min-width: 0;
            font-family: var(--arc-font-mono);
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        /* Clean rounded approval card (uniform 1px border avoids broken corner arcs with mixed border-left). */
        .mob-perm-strip {
            display: flex;
            flex-direction: column;
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            gap: 12px;
            padding: 14px 16px;
            border-radius: 16px;
            border: 1px solid var(--arc-warning);
            background-color: var(--arc-surface);
        }

        .mob-choice-btn {
            width: 100%;
            max-width: 100%;
            min-width: 0;
            min-height: 44px;
            height: auto;
            box-sizing: border-box;
            padding: 10px 14px;
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: flex-start;
            text-align: left;
            white-space: normal;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        .mob-choice-btn * {
            min-width: 0;
            max-width: 100%;
            white-space: normal !important;
            overflow-wrap: anywhere;
            word-break: break-word;
        }

        .mob-composer {
            display: flex;
            flex-direction: column;
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            gap: 8px;
            padding: 10px 12px;
            background-color: var(--arc-surface);
            border-top: 1px solid var(--arc-border-subtle);
        }

        .mob-composer-row {
            display: flex;
            flex-direction: row;
            align-items: center;
            width: 100%;
            min-width: 0;
            gap: 8px;
        }

        /* The composer is the positioning parent, so the button floats over the end of the timeline. */
        .mob-composer { position: relative; }

        .mob-composer-input .mob-textarea-input { padding: 9px 12px; }
        .mob-composer-input .mob-textarea-input::placeholder { white-space: nowrap; }
        .mob-composer-input .mob-textarea-scroll { min-height: 44px !important; }

        .mob-jump-to-end {
            position: absolute;
            top: -52px;
            right: 14px;
            border-radius: 999px;
            background-color: var(--arc-surface-raised);
            border: 1px solid var(--arc-border);
        }

        .mob-one-line {
            min-width: 0;
            overflow: hidden;
            text-overflow: ellipsis;
            white-space: nowrap;
        }

        .mob-three-lines {
            display: -webkit-box;
            -webkit-box-orient: vertical;
            -webkit-line-clamp: 3;
            line-clamp: 3;
            min-width: 0;
            overflow: hidden;
            overflow-wrap: anywhere;
        }

        .mob-inline-icon {
            width: 14px;
            height: 14px;
            flex-shrink: 0;
            pointer-events: none;
        }

        .mob-option-section {
            display: flex;
            flex-direction: column;
            gap: 6px;
        }

        .mob-chip-row {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            width: 100%;
            min-width: 0;
            gap: 6px;
        }

        .mob-choice-chips {
            display: flex;
            flex-direction: row;
            flex: 1 1 0;
            min-width: 0;
            gap: 6px;
        }

        .mob-choice-chips .mob-option-chip { flex: 0 1 auto; }

        .mob-stop-btn { color: var(--arc-danger); }

        .mob-composer .mob-step-row { align-items: center; }

        .mob-option-chip,
        .mob-attachment-chip {
            display: flex;
            flex-direction: row;
            align-items: center;
            max-width: 100%;
            min-width: 0;
            min-height: 32px;
            box-sizing: border-box;
            gap: 5px;
            padding: 5px 10px;
            border-radius: 999px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-secondary);
            font-size: var(--arc-type-xs);
        }

        .mob-attachment-chip { padding: 0 0 0 10px; }

        .mob-tray-body {
            display: flex;
            flex-direction: column;
            width: 100%;
            max-height: 260px;
            box-sizing: border-box;
            gap: 8px;
            padding: 4px 6px;
            overflow-y: auto;
        }

        .mob-queued {
            display: flex;
            flex-direction: column;
            flex-shrink: 0;
            gap: 2px;
            padding: 8px 10px 0;
            border-radius: 10px;
            background-color: var(--arc-surface-muted);
            font-size: 13px;
        }

        .mob-queued-actions {
            display: flex;
            flex-direction: row;
            justify-content: flex-end;
        }

        .mob-task-row {
            display: flex;
            flex-direction: row;
            align-items: flex-start;
            flex-shrink: 0;
            gap: 7px;
            font-size: 13px;
        }

        .mob-task-active { color: var(--arc-accent); }
        .mob-task-done { color: var(--arc-text-muted); }

        .mob-work-header {
            display: flex;
            flex-direction: row;
            align-items: center;
            align-self: flex-start;
            max-width: 100%;
            min-height: 32px;
            gap: 5px;
            font-size: 13px;
            color: var(--arc-text-secondary);
        }

        .mob-thought {
            padding: 2px 10px;
            border-left: 2px solid var(--arc-border);
            color: var(--arc-text-secondary);
            font-size: 13px;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .mob-step-detail {
            display: flex;
            flex-direction: column;
            width: 100%;
            min-width: 0;
            box-sizing: border-box;
            gap: 4px;
            padding: 8px 10px;
            border-radius: 8px;
            border: 1px solid var(--arc-border-subtle);
        }

        .mob-step-output {
            min-width: 0;
            font-family: var(--arc-font-mono);
            font-size: 11px;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .mob-diff-added { color: var(--arc-success); flex-shrink: 0; }
        .mob-diff-removed { color: var(--arc-danger); flex-shrink: 0; }
        .mob-step-failed, .mob-turn-error { color: var(--arc-danger); }
        .mob-turn-error { font-size: 13px; overflow-wrap: anywhere; }

        .mob-sent-attachment {
            display: flex;
            flex-direction: row;
            align-items: center;
            min-width: 0;
            gap: 5px;
            padding-top: 4px;
            font-size: 12px;
        }

        .mob-voice-bar {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: center;
            min-height: 44px;
            border-radius: 12px;
            padding: 8px 14px;
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
            font-weight: 600;
            gap: 8px;
        }

        .mob-autocomplete {
            display: flex;
            flex-direction: column;
            gap: 6px;
            padding: 8px;
            border-radius: 14px;
            background-color: var(--arc-surface-raised);
            border: 1px solid var(--arc-border);
        }

        .mob-autocomplete-list {
            display: flex;
            flex-direction: column;
            gap: 2px;
            max-height: 220px;
            overflow-y: auto;
        }

        .mob-mention-tabs {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            gap: 6px;
            width: 100%;
            min-width: 0;
        }

        .mob-mention-tab {
            display: inline-flex;
            align-items: center;
            min-height: 28px;
            padding: 4px 10px;
            border-radius: 999px;
            border: 1px solid transparent;
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-secondary);
            font-size: var(--arc-type-xs);
            font-weight: 600;
            white-space: nowrap;
        }

        .mob-mention-tab-active {
            background-color: var(--arc-accent-subtle);
            border-color: var(--arc-accent);
            color: var(--arc-accent);
        }

        .mob-mention-row {
            width: 100%;
            min-height: 38px;
            justify-content: flex-start;
            text-align: left;
        }

        .mob-mention-empty {
            padding: 8px 6px;
            text-align: center;
            font-size: var(--arc-type-xs);
        }

        .mob-dispatch-banner {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
        }

        .mob-term-host {
            display: flex;
            flex-direction: column;
            flex: 1;
            min-height: 220px;
            width: 100%;
            background-color: #0D1117;
        }

        .mob-shortcut-bar {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            align-items: center;
            gap: 6px;
            padding: 8px 10px;
            background-color: var(--arc-surface);
            border-top: 1px solid var(--arc-border-subtle);
        }

        .mob-chip {
            padding: 6px 10px;
            border-radius: 8px;
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            font-size: var(--arc-type-xs);
            font-family: var(--arc-font-mono);
            font-weight: 600;
        }

        .mob-code-view {
            width: 100%;
            max-width: 100%;
            min-width: 0;
            box-sizing: border-box;
            padding: 11px 12px;
            border-radius: 10px;
            background-color: var(--arc-surface-muted);
            font-family: var(--arc-font-mono);
            font-size: 12px;
            line-height: 1.45;
            color: var(--arc-foreground);
            white-space: pre-wrap;
            overflow-wrap: anywhere;
            word-break: break-word;
            overflow-x: auto;
        }

        .mob-diff-container {
            display: flex;
            flex-direction: column;
            border-radius: 12px;
            overflow: hidden;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border);
            font-family: var(--arc-font-mono);
            font-size: 12px;
        }

        .mob-diff-line {
            padding: 2px 10px;
            font-family: var(--arc-font-mono);
            font-size: 12px;
            line-height: 1.45;
        }

        .mob-diff-added {
            background-color: rgba(34, 197, 94, 0.14);
            color: var(--arc-success);
        }

        .mob-diff-removed {
            background-color: rgba(239, 68, 68, 0.14);
            color: var(--arc-danger);
        }

        .mob-diff-hunk {
            background-color: var(--arc-accent-subtle);
            color: var(--arc-accent);
            font-weight: 600;
        }

        .mob-diff-note {
            background-color: var(--arc-surface-muted);
            color: var(--arc-text-muted);
        }

        .mob-diff-context {
            color: var(--arc-foreground);
        }

        .mob-banner-warn {
            display: flex;
            flex-direction: row;
            align-items: center;
            justify-content: space-between;
            gap: 10px;
            padding: 10px 14px;
            background-color: var(--arc-warning-subtle);
            border-bottom: 1px solid var(--arc-border-subtle);
        }

        .mob-image-preview {
            max-width: 100%;
            max-height: 360px;
            border-radius: 10px;
            object-fit: contain;
            display: block;
        }

        .mob-avatar {
            display: flex;
            align-items: center;
            justify-content: center;
            border-radius: 11px;
            font-weight: 700;
            color: #FFFFFF;
            flex-shrink: 0;
        }

        .mob-avatar-svg {
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            border: 1px solid var(--arc-border-subtle);
        }

        .mob-agent-svg {
            display: block;
        }

        .mob-chip-wrap {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            gap: 8px;
            align-items: center;
        }

        .mob-chip-selectable {
            display: inline-flex;
            align-items: center;
            gap: 6px;
            padding: 6px 12px;
            border-radius: 9999px;
            font-size: var(--arc-type-xs);
            font-weight: 600;
            background-color: var(--arc-surface-muted);
            color: var(--arc-foreground);
            border: 1px solid var(--arc-border-subtle);
        }

        .mob-chip-selected {
            background-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
            border-color: var(--arc-accent);
        }

        .mob-week-strip {
            display: flex;
            flex-direction: row;
            gap: 6px;
            width: 100%;
            align-items: stretch;
        }

        .mob-day-chip {
            display: flex;
            flex-direction: column;
            flex: 1 1 0;
            min-width: 0;
            align-items: center;
            justify-content: center;
            gap: 3px;
            padding: 8px 4px;
            border-radius: 10px;
            background-color: var(--arc-surface);
            border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground);
        }

        .mob-day-chip-selected {
            background-color: var(--arc-accent);
            border-color: var(--arc-accent);
            color: var(--arc-accent-foreground);
        }

        .mob-day-chip-today {
            border-color: var(--arc-accent);
        }

        .mob-day-dot {
            width: 6px;
            height: 6px;
            border-radius: 9999px;
            background-color: var(--arc-accent);
        }

        .mob-day-dot-overdue {
            background-color: var(--arc-danger);
        }

        .mob-day-dot-needs {
            background-color: var(--arc-warning);
        }

        .mob-progress-track {
            width: 100%;
            height: 8px;
            border-radius: 9999px;
            background-color: var(--arc-surface-muted);
            overflow: hidden;
        }

        .mob-progress-fill {
            height: 100%;
            border-radius: 9999px;
            background-color: var(--arc-accent);
        }

        .mob-progress-fill-warn {
            background-color: var(--arc-warning);
        }

        .mob-progress-fill-danger {
            background-color: var(--arc-danger);
        }

        .mob-grid-2col {
            display: flex;
            flex-direction: row;
            flex-wrap: wrap;
            gap: 10px;
        }

        .mob-stat-tile {
            display: flex;
            flex-direction: column;
            flex: 1 1 44%;
            min-width: 120px;
            padding: 10px 12px;
            border-radius: 12px;
            background-color: var(--arc-surface-muted);
            gap: 2px;
        }

        /* ==================== Touch-Scrollable Multiline TextArea ==================== */
        .mob-textarea-field {
            display: flex;
            flex-direction: column;
            width: 100%;
            gap: 6px;
        }

        .mob-textarea-label {
            font-size: 12px;
            font-weight: 600;
            color: var(--arc-text-secondary);
            padding: 0 4px;
        }

        .mob-textarea-scroll {
            display: flex;
            flex-direction: column;
            width: 100%;
            box-sizing: border-box;
            overflow-y: auto;
            overflow-x: hidden;
            border-radius: 14px;
            border: 1px solid var(--arc-border-strong);
            background-color: var(--arc-surface);
        }

        .mob-textarea-scroll:focus-within {
            border-color: var(--arc-accent);
        }

        .mob-textarea-scroll[data-invalid="true"] {
            border-color: var(--arc-danger);
        }

        .mob-textarea-scroll[data-disabled="true"] {
            opacity: 0.5;
            pointer-events: none;
            background-color: var(--arc-surface-muted);
        }

        .mob-textarea-input {
            display: block;
            width: 100%;
            min-width: 0;
            flex-shrink: 0;
            box-sizing: border-box;
            field-sizing: content;
            padding: 14px;
            border: 0;
            border-radius: 0;
            background-color: transparent;
            color: var(--arc-foreground);
            font-size: 16px;
            line-height: 1.625;
            outline: none;
            white-space: pre-wrap;
            overflow-wrap: anywhere;
        }

        .mob-textarea-input::placeholder {
            color: var(--arc-text-muted);
        }

        .mob-textarea-input:focus-visible {
            outline: none;
            border-color: transparent;
        }

        .mob-textarea-error {
            font-size: 12px;
            font-weight: 500;
            color: var(--arc-danger);
            padding: 0 4px;
        }
        """;

    public static void Register() => AppStyleSheets.RegisterOrUpdate(Css, SourceName);
}
