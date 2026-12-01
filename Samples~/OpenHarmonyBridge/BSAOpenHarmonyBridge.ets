// Optional UI-thread ArkTS ResourceManager bridge for Tuanjie Engine (1.7.1+)
// Place in Assets/Plugins/OpenHarmony/BSAOpenHarmonyBridge.ets (and enable OpenHarmony platform in Inspector)
// ONLY if running in a custom container where neither /data/storage/el1/bundle nor /proc/self/fd exposes the HAP.
// For Tuanjie 1.5.x - 1.7.0, adjust the REGISTER_GLOBAL_CALL_OBJECT import to your project's tuanjieLib path.

import { REGISTER_GLOBAL_CALL_OBJECT } from 'classesLib';
import { common } from '@kit.AbilityKit';
import { resourceManager } from '@kit.LocalizationKit';
import { util } from '@kit.ArkTS';

export class BSAOpenHarmonyBridge {
  private heldRawPath: string = '';
  private base64Helper: util.Base64Helper = new util.Base64Helper();

  getBundleCodeDir(): string {
    try {
      const ctx = getContext(this) as common.UIAbilityContext;
      return ctx?.bundleCodeDir ?? '';
    } catch (_) {
      return '';
    }
  }

  getArchiveFd(rawfileSubDir: string): number {
    try {
      const ctx = getContext(this) as common.UIAbilityContext;
      const mgr = ctx.resourceManager;
      const sampleFile = this.findFirstRawFile(mgr, rawfileSubDir) || this.findFirstRawFile(mgr, 'Data') || this.findFirstRawFile(mgr, '');
      if (!sampleFile) {
        return -1;
      }
      const rawFd: resourceManager.RawFileDescriptor = mgr.getRawFdSync(sampleFile);
      this.heldRawPath = sampleFile;
      return rawFd.fd;
    } catch (_) {
      return -1;
    }
  }

  releaseArchiveFd(): void {
    if (!this.heldRawPath) {
      return;
    }
    try {
      const ctx = getContext(this) as common.UIAbilityContext;
      ctx.resourceManager.closeRawFdSync(this.heldRawPath);
    } catch (_) {
      // Ignore close errors
    }
    this.heldRawPath = '';
  }

  listFiles(rawfileSubDir: string): Array<string> {
    const results: Array<string> = [];
    try {
      const ctx = getContext(this) as common.UIAbilityContext;
      const mgr = ctx.resourceManager;
      const cleanRoot = rawfileSubDir ? rawfileSubDir.replace(/^\/+|\/+$/g, '') : '';
      this.walkRawDir(mgr, cleanRoot, cleanRoot, results);
    } catch (_) {
      // Directory may not exist if StreamingAssets is empty
    }
    return results;
  }

  readFileBase64(rawfileRelativePath: string): string {
    const ctx = getContext(this) as common.UIAbilityContext;
    const data: Uint8Array = ctx.resourceManager.getRawFileContentSync(rawfileRelativePath);
    if (data.byteLength === 0) {
      return '';
    }
    return this.base64Helper.encodeToStringSync(data);
  }

  private findFirstRawFile(mgr: resourceManager.ResourceManager, dir: string): string {
    const cleanDir = dir ? dir.replace(/^\/+|\/+$/g, '') : '';
    try {
      const entries = mgr.getRawFileListSync(cleanDir);
      for (let i = 0; i < entries.length; i++) {
        const child = cleanDir ? `${cleanDir}/${entries[i]}` : entries[i];
        if (this.isRawFile(mgr, child)) {
          return child;
        }
        const nested = this.findFirstRawFile(mgr, child);
        if (nested) {
          return nested;
        }
      }
    } catch (_) {
      // Ignore missing directory
    }
    return '';
  }

  private walkRawDir(
    mgr: resourceManager.ResourceManager,
    rootPrefix: string,
    currentDir: string,
    results: Array<string>
  ): void {
    const entries = mgr.getRawFileListSync(currentDir);
    for (let i = 0; i < entries.length; i++) {
      const fullPath = currentDir ? `${currentDir}/${entries[i]}` : entries[i];
      if (this.isRawFile(mgr, fullPath)) {
        const rel = rootPrefix ? fullPath.substring(rootPrefix.length + 1) : fullPath;
        results.push(rel);
      } else {
        this.walkRawDir(mgr, rootPrefix, fullPath, results);
      }
    }
  }

  private isRawFile(mgr: resourceManager.ResourceManager, rawPath: string): boolean {
    try {
      mgr.getRawFdSync(rawPath);
      mgr.closeRawFdSync(rawPath);
      return true;
    } catch (_) {
      return false;
    }
  }
}

REGISTER_GLOBAL_CALL_OBJECT('BSAOpenHarmonyBridge', new BSAOpenHarmonyBridge());
