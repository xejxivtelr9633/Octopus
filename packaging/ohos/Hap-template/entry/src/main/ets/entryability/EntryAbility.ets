import { AbilityConstant, bundleManager, Configuration, UIAbility, Want } from '@kit.AbilityKit';
import { deviceInfo } from '@kit.BasicServicesKit';
import { window } from '@kit.ArkUI';
import { hilog } from '@kit.PerformanceAnalysisKit';
import bridge from 'libavalonia_ohos_bridge.so';
import octopusBridge from 'liboctopus_ohos_bridge.so';
import { registerSystemRequests } from '../services/SystemRequests';
import { StatusBar } from '../services/StatusBar';
import { reportStageDestroyed } from './ChildWindows';
import { HostLifecycle, PlatformWindow, updateTheme } from './PlatformWindow';

export default class EntryAbility extends UIAbility {
  private platformWindow: PlatformWindow | undefined = undefined;
  private stopSystemRequests: (() => void) | undefined = undefined;
  private foreground: boolean | undefined = undefined;
  private configured: boolean = false;
  private pendingUri: string | undefined = undefined;

  onCreate(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    this.captureIncomingUri(want);
  }

  onNewWant(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    this.captureIncomingUri(want);
    if (this.configured) {
      this.flushPendingUri();
    }
  }

  onWindowStageCreate(windowStage: window.WindowStage): void {
    try {
      bridge.configureFiles(this.context.filesDir);
      this.configureOctopusEnvironment();
      const mainWindow = windowStage.getMainWindowSync();
      bridge.configureInputMethod(mainWindow.getWindowProperties().id);
      const statusBar = new StatusBar(this.context);
      const stopRequests = registerSystemRequests(this.context, mainWindow, windowStage, false, true, true,
        (operation: string, argument: string): Promise<string | null> => statusBar.execute(operation, argument));
      this.stopSystemRequests = (): void => {
        statusBar.stop();
        stopRequests();
      };
      bridge.reportTrayEvent(0n, '');
      updateTheme(this.context.config, this.context);
      this.configured = true;
      if (this.foreground !== undefined) {
        this.reportForeground(this.foreground);
      }
      this.platformWindow = new PlatformWindow(windowStage, mainWindow);
      this.platformWindow.start();
      windowStage.loadContent('pages/Index', (error) => {
        if (error.code) {
          hilog.error(0x0202, 'AvaloniaOHOS', 'loadContent: %{public}d', error.code);
        }
      });
      this.flushPendingUri();
    } catch (error) {
      hilog.error(0x0202, 'AvaloniaOHOS', '%{public}s', (error as Error).message);
    }
  }

  onWindowStageWillDestroy(_windowStage: window.WindowStage): void {
    this.platformWindow?.stop();
    this.platformWindow = undefined;
    this.configured = false;
    this.stopSystemRequests?.();
    this.stopSystemRequests = undefined;
  }

  onWindowStageDestroy(): void {
    reportStageDestroyed();
  }

  onForeground(): void {
    this.reportForeground(true);
  }

  onBackground(): void {
    this.reportForeground(false);
  }

  onConfigurationUpdate(config: Configuration): void {
    if (this.configured) {
      updateTheme(config, this.context);
    }
  }

  private reportForeground(foreground: boolean): void {
    this.foreground = foreground;
    if (this.configured) {
      bridge.setLifecycle(foreground ? HostLifecycle.ApplicationForeground : HostLifecycle.ApplicationBackground);
    }
  }

  private captureIncomingUri(want: Want): void {
    const uri = want.uri;
    if (uri !== undefined && uri.length > 0) {
      this.pendingUri = uri;
    }
  }

  private flushPendingUri(): void {
    if (this.pendingUri === undefined) {
      return;
    }
    const uri = this.pendingUri;
    this.pendingUri = undefined;
    try {
      const accepted = octopusBridge.openUri(uri);
      if (!accepted) {
        hilog.warn(0x0202, 'OctopusOHOS', 'Incoming URI was not accepted by managed host');
      }
    } catch (error) {
      hilog.warn(0x0202, 'OctopusOHOS', 'openUri failed: %{public}s', (error as Error).message);
    }
  }

  private configureOctopusEnvironment(): void {
    try {
      const deviceModel = this.resolveDeviceModel();
      const osVersion = this.resolveOsVersion();
      const appVersion = this.resolveAppVersion();
      octopusBridge.configureEnvironment(this.context.filesDir, deviceModel, osVersion, appVersion);
    } catch (error) {
      hilog.warn(0x0202, 'OctopusOHOS', 'configureEnvironment failed: %{public}s', (error as Error).message);
    }
  }

  private resolveDeviceModel(): string {
    const marketName = deviceInfo.marketName?.trim() ?? '';
    if (marketName.length > 0) {
      return marketName;
    }
    const model = deviceInfo.productModel?.trim() ?? '';
    const brand = (deviceInfo.brand?.trim() || deviceInfo.manufacture?.trim()) ?? '';
    if (model.length > 0) {
      if (brand.length > 0 && !model.toLowerCase().startsWith(brand.toLowerCase())) {
        return `${brand} ${model}`;
      }
      return model;
    }
    return brand;
  }

  private resolveOsVersion(): string {
    const fullName = (deviceInfo.osFullName?.trim() || deviceInfo.displayVersion?.trim()) ?? '';
    const api = deviceInfo.sdkApiVersion;
    if (fullName.length > 0) {
      if (api > 0 && !fullName.toUpperCase().includes('API')) {
        return `${fullName} (API ${api})`;
      }
      return fullName;
    }
    return api > 0 ? `HarmonyOS (API ${api})` : '';
  }

  private resolveAppVersion(): string {
    try {
      const info = bundleManager.getBundleInfoForSelfSync(bundleManager.BundleFlag.GET_BUNDLE_INFO_DEFAULT);
      const name = info.versionName?.trim() ?? '';
      if (name.length > 0) {
        return info.versionCode > 0 ? `${name} (${info.versionCode})` : name;
      }
    } catch (_error) {
      // Fall back to the managed assembly informational version.
    }
    return '';
  }
}
