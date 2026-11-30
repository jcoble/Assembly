import QRCode from 'qrcode';
import {
  listPhoneDevices,
  requestPhonePairing,
  revokePhoneDevice,
  type PhoneDeviceDto,
  type PhonePairingDto
} from '@/shared/api';

/** What `phone/pairing` returns; `expiresAt` is in milliseconds. */
export type PhonePairing = PhonePairingDto;
export type PhoneDevice = PhoneDeviceDto;
export type PhonePanel = { pairing: PhonePairing; qr: string; devices: PhoneDevice[] };
export type PhoneTarget = { name: string; machine?: string };

/** The JSON the phone scans: `{"v":1,"url":…,"machine":…,"code":…}`. */
export function pairingQrPayload(pairing: PhonePairing): string {
  return JSON.stringify({
    v: 1,
    url: pairing.url,
    machine: pairing.machineName,
    code: pairing.code
  });
}

export async function loadPhoneDevices(
  target: PhoneTarget,
  signal: AbortSignal
): Promise<PhoneDevice[]> {
  const result = await listPhoneDevices(target.machine, { signal });
  return result?.devices ?? [];
}

/** Makes a new pairing code, its QR image and the paired phones list; `null` once `signal` aborts. */
export async function loadPhonePanel(
  target: PhoneTarget,
  signal: AbortSignal
): Promise<PhonePanel | null> {
  const pairing = await requestPhonePairing(
    { machineName: target.name, machine: target.machine },
    { signal }
  );
  if (signal.aborted) return null;
  const qr = await QRCode.toDataURL(pairingQrPayload(pairing), {
    margin: 2,
    width: 440,
    errorCorrectionLevel: 'M'
  });
  if (signal.aborted) return null;
  const devices = await loadPhoneDevices(target, signal);
  return signal.aborted ? null : { pairing, qr, devices };
}

export async function removePhoneDevice(
  target: PhoneTarget,
  deviceId: string,
  signal: AbortSignal
): Promise<void> {
  await revokePhoneDevice(deviceId, target.machine, { signal });
}
