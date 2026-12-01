using System.Text;

namespace Octopus.Terminal.ShellIntegration;

/// <summary>
/// Materializes idempotent OSC 133 / 633 shell integration scripts for zsh, bash, fish, and PowerShell,
/// and provides copyable manual setup snippets for SSH / remote shells.
/// </summary>
public static class ShellIntegrationScripts
{
    public const string ZshInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for Zsh
if [[ -o interactive && -z "$OCTOPUS_SHELL_INTEGRATION_LOADED" ]]; then
  export OCTOPUS_SHELL_INTEGRATION_LOADED=1
  __octopus_preexec_ran=0
  __octopus_ps1_wrapped=0

  __octopus_osc7() {
    printf '\033]7;file://%s%s\007' "${HOST:-localhost}" "$PWD"
  }

  __octopus_precmd() {
    local __ec=$?
    if (( __octopus_preexec_ran )); then
      printf '\033]133;D;%d\007' "$__ec"
    else
      printf '\033]133;D\007'
    fi
    __octopus_preexec_ran=0
    __octopus_osc7
    printf '\033]133;A\007'
    # PS1 is only final once the user's rc files ran; wrap it at the first prompt.
    if (( ! __octopus_ps1_wrapped )); then
      __octopus_ps1_wrapped=1
      PS1=$'%{\033]133;A\007%}'"${PS1}"$'%{\033]133;B\007%}'
    fi
    # Restore $? so precmd hooks registered after us still see the real exit code.
    return $__ec
  }

  __octopus_preexec() {
    __octopus_preexec_ran=1
    local __cmd="${1//$'\n'/ }"
    __cmd="${__cmd//$'\r'/ }"
    printf '\033]133;E;%s\007' "$__cmd"
    printf '\033]133;C\007'
  }

  autoload -Uz add-zsh-hook
  add-zsh-hook precmd __octopus_precmd
  add-zsh-hook preexec __octopus_preexec
fi
""";

    public const string BashInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for Bash
# Reproduce bash's startup files: /etc/profile plus the first readable login
# file. ~/.bashrc is sourced only when no login file ran (a login file that
# sources ~/.bashrc itself would otherwise run it twice).
__octopus_profile_loaded=0
if [ -r /etc/profile ]; then . /etc/profile; fi
if [ -r "$HOME/.bash_profile" ]; then
  . "$HOME/.bash_profile"; __octopus_profile_loaded=1
elif [ -r "$HOME/.bash_login" ]; then
  . "$HOME/.bash_login"; __octopus_profile_loaded=1
elif [ -r "$HOME/.profile" ]; then
  . "$HOME/.profile"; __octopus_profile_loaded=1
fi
if [ "$__octopus_profile_loaded" -eq 0 ] && [ -r "$HOME/.bashrc" ]; then
  . "$HOME/.bashrc"
fi
unset __octopus_profile_loaded

if [ -z "${OCTOPUS_SHELL_INTEGRATION_LOADED:-}" ]; then
  export OCTOPUS_SHELL_INTEGRATION_LOADED=1
  __octopus_in_cmd=0

  # Keep any DEBUG trap the user set in their startup files so it keeps firing.
  __octopus_prev_debug_trap="$(trap -p DEBUG)"
  case "$__octopus_prev_debug_trap" in
    "trap -- '"*)
      __octopus_prev_debug_trap=${__octopus_prev_debug_trap#trap -- \'}
      __octopus_prev_debug_trap=${__octopus_prev_debug_trap%\' DEBUG} ;;
    "trap -- "*)
      # $'...' or other quoting: unquote once to recover the command text.
      __octopus_prev_debug_trap=${__octopus_prev_debug_trap#trap -- }
      __octopus_prev_debug_trap=${__octopus_prev_debug_trap% DEBUG}
      eval "__octopus_prev_debug_trap=$__octopus_prev_debug_trap" ;;
    *) __octopus_prev_debug_trap="" ;;
  esac

  __octopus_debug_trap() {
    if [ "$__octopus_in_cmd" -eq 0 ] && [ "${BASH_COMMAND:-}" != "__octopus_prompt_cmd" ]; then
      __octopus_in_cmd=1
      local __cmd="${BASH_COMMAND//$'\n'/ }"
      printf '\033]133;E;%s\007' "$__cmd"
      printf '\033]133;C\007'
    fi
    if [ -n "$__octopus_prev_debug_trap" ]; then
      eval "$__octopus_prev_debug_trap"
    fi
  }

  __octopus_restore_status() { return "$1"; }

  __octopus_prompt_cmd() {
    local __ec=$?
    if [ "$__octopus_in_cmd" -eq 1 ]; then
      printf '\033]133;D;%d\007' "$__ec"
      __octopus_in_cmd=0
    fi
    printf '\033]7;file://%s%s\007' "${HOSTNAME:-localhost}" "$PWD"
    printf '\033]133;A\007'
    local __pc
    for __pc in ${__octopus_prompt_command+"${__octopus_prompt_command[@]}"}; do
      # Bash gives each PROMPT_COMMAND array element the command's status, not the previous hook's.
      __octopus_restore_status "$__ec"
      eval "$__pc"
    done
    return "$__ec"
  }

  __octopus_prompt_command=()
  case "$(declare -p PROMPT_COMMAND 2>/dev/null)" in
    "declare -a"*)
      __octopus_prompt_command=("${PROMPT_COMMAND[@]}")
      PROMPT_COMMAND=(__octopus_prompt_cmd) ;;
    *)
      if [ -n "${PROMPT_COMMAND:-}" ]; then __octopus_prompt_command=("$PROMPT_COMMAND"); fi
      PROMPT_COMMAND=__octopus_prompt_cmd ;;
  esac
  PS1="\[\033]133;A\007\]${PS1}\[\033]133;B\007\]"
  trap '__octopus_debug_trap' DEBUG
fi
""";

    public const string FishInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for Fish
if not set -q OCTOPUS_SHELL_INTEGRATION_LOADED
    set -gx OCTOPUS_SHELL_INTEGRATION_LOADED 1
    set -g __octopus_has_cmd 0

    function __octopus_preexec --on-event fish_preexec
        set -g __octopus_has_cmd 1
        set -l cmd (string replace -a \n ' ' -- "$argv[1]")
        printf '\033]133;E;%s\007' "$cmd"
        printf '\033]133;C\007'
    end

    function __octopus_postexec --on-event fish_postexec
        set -l ec $status
        if test "$__octopus_has_cmd" = "1"
            printf '\033]133;D;%d\007' "$ec"
            set -g __octopus_has_cmd 0
        end
    end

    function __octopus_prompt --on-event fish_prompt
        printf '\033]7;file://%s%s\007' (hostname) "$PWD"
        printf '\033]133;A\007'
    end
end
""";

    public const string PowerShellInitScript = """
# Octopus Shell Integration (OSC 133 + OSC 7) for PowerShell
if (-not $env:OCTOPUS_SHELL_INTEGRATION_LOADED) {
    $env:OCTOPUS_SHELL_INTEGRATION_LOADED = '1'
    $script:__OctopusOrigPrompt = $function:prompt
    $script:__OctopusHasRun = $false

    function global:prompt {
        $ec = if ($?) { 0 } elseif ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 1 }
        $esc = [char]0x1b
        $bel = [char]0x07
        if ($script:__OctopusHasRun) {
            [Console]::Write("${esc}]133;D;${ec}${bel}")
        }
        $script:__OctopusHasRun = $true
        $cwd = (Get-Location).ProviderPath
        [Console]::Write("${esc}]7;file://${env:COMPUTERNAME}/${cwd}${bel}")
        [Console]::Write("${esc}]133;A${bel}")
        $inner = if ($script:__OctopusOrigPrompt) { & $script:__OctopusOrigPrompt } else { "PS $cwd> " }
        return "${inner}${esc}]133;B${bel}"
    }
}
""";

    // Runs as $ZDOTDIR/.zshenv: source the user's real .zshenv, then restore the
    // user's ZDOTDIR (it may be set inside that file, which the launch env never
    // sees). zsh then loads the user's own .zprofile/.zshrc/.zlogin untouched,
    // so HISTFILE and friends resolve against the real ZDOTDIR.
    private const string ZshProxyZshenv = """
__octopus_orig="${OCTOPUS_ORIG_ZDOTDIR:-$HOME}"
[[ -r "$__octopus_orig/.zshenv" ]] && source "$__octopus_orig/.zshenv"
if [[ "$ZDOTDIR" == "$OCTOPUS_ZDOTDIR" ]]; then
  if [[ -n "$OCTOPUS_ORIG_ZDOTDIR" ]]; then
    export ZDOTDIR="$OCTOPUS_ORIG_ZDOTDIR"
  else
    unset ZDOTDIR
  fi
fi
unset __octopus_orig
[[ -o interactive && -r "$OCTOPUS_ZDOTDIR/octopus-integration.zsh" ]] && source "$OCTOPUS_ZDOTDIR/octopus-integration.zsh"
""";

    public static string MaterializeZshDirectory(string rootDir)
    {
        var dir = Path.Combine(rootDir, "zsh");
        Directory.CreateDirectory(dir);
        WriteIfChanged(Path.Combine(dir, "octopus-integration.zsh"), ZshInitScript);
        WriteIfChanged(Path.Combine(dir, ".zshenv"), ZshProxyZshenv);
        // ZDOTDIR is restored in .zshenv, so proxy rc files are never read.
        // Remove stale ones written by older versions.
        foreach (var stale in new[] { ".zprofile", ".zshrc", ".zlogin" })
        {
            var path = Path.Combine(dir, stale);
            if (File.Exists(path)) File.Delete(path);
        }
        return dir;
    }

    public static string MaterializeBashScript(string rootDir)
    {
        var dir = Path.Combine(rootDir, "bash");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "octopus-init.bash");
        WriteIfChanged(file, BashInitScript);
        return file;
    }

    public static string MaterializeFishScript(string rootDir)
    {
        var dir = Path.Combine(rootDir, "fish");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "octopus-init.fish");
        WriteIfChanged(file, FishInitScript);
        return file;
    }

    public static string MaterializePowerShellScript(string rootDir)
    {
        var dir = Path.Combine(rootDir, "pwsh");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "octopus-init.ps1");
        WriteIfChanged(file, PowerShellInitScript);
        return file;
    }

    /// <summary>Copyable rc snippet for SSH / remote hosts where local injection does not apply.</summary>
    public static string GetManualSetupSnippet(string shellName) => shellName.Trim().ToLowerInvariant() switch
    {
        "zsh" => "[[ \"$TERM_PROGRAM\" == \"Octopus\" ]] && precmd() { printf '\\033]133;D;%d\\007\\033]133;A\\007' $?; } && preexec() { printf '\\033]133;E;%s\\007\\033]133;C\\007' \"$1\"; }",
        "bash" => "[[ \"$TERM_PROGRAM\" == \"Octopus\" ]] && PROMPT_COMMAND='printf \"\\033]133;D;%d\\007\\033]133;A\\007\" $?'",
        "fish" => "if test \"$TERM_PROGRAM\" = Octopus; function __oct_pre --on-event fish_preexec; printf '\\033]133;E;%s\\007\\033]133;C\\007' \"$argv[1]\"; end; function __oct_post --on-event fish_postexec; printf '\\033]133;D;%d\\007\\033]133;A\\007' $status; end; end",
        "pwsh" or "powershell" => "if ($env:TERM_PROGRAM -eq 'Octopus') { function prompt { \"$([char]27)]133;D;$LASTEXITCODE$([char]7)$([char]27)]133;A$([char]7)PS $($executionContext.SessionState.Path.CurrentLocation)> $([char]27)]133;B$([char]7)\" } }",
        _ => GetManualSetupSnippet("zsh"),
    };

    private static void WriteIfChanged(string path, string content)
    {
        var normalized = content.Replace("\r\n", "\n");
        if (File.Exists(path) && string.Equals(File.ReadAllText(path, Encoding.UTF8), normalized, StringComparison.Ordinal))
        {
            return;
        }
        File.WriteAllText(path, normalized, new UTF8Encoding(false));
    }
}
