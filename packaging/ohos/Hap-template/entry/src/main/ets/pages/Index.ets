import bridge from 'libavalonia_ohos_bridge.so';
import { AvaloniaSurfaceHost } from '../components/AvaloniaSurfaceHost';

@Entry
@Component
struct OctopusMainPage {
  private readonly enableAccessibility: boolean = false;

  onBackPress(): boolean {
    return bridge.requestBack();
  }

  build() {
    Column() {
      AvaloniaSurfaceHost({
        enableAccessibility: this.enableAccessibility,
        enableInboundDrop: true,
        enableTextDragSource: true
      }).width('100%').height('100%')
    }.width('100%').height('100%')
  }
}
