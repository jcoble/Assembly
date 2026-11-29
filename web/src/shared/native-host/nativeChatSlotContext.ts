import { getContext, setContext } from 'svelte';
import type { NativeChatSlotBridge } from './nativeChatSlotBridge';

const NATIVE_CHAT_SLOT_BRIDGE_KEY = Symbol('assembly.nativeChatSlotBridge');

export function setNativeChatSlotBridge(bridge: NativeChatSlotBridge): void {
  setContext(NATIVE_CHAT_SLOT_BRIDGE_KEY, bridge);
}

export function getNativeChatSlotBridge(): NativeChatSlotBridge | undefined {
  return getContext<NativeChatSlotBridge | undefined>(NATIVE_CHAT_SLOT_BRIDGE_KEY);
}
