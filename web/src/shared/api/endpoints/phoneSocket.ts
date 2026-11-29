import { socketClient, type SocketCallOptions } from '../socket/socketClient';

/** Issued pairing code and endpoint returned by .NET `phone/pairing`. */
export interface PhonePairingDto {
  url: string;
  machineName: string;
  code: string;
  expiresAt: number;
}

/** One paired mobile device returned by .NET `phone/devices`. */
export interface PhoneDeviceDto {
  id: string;
  name: string;
  createdAt: number;
  lastSeenAt?: number | null;
}

/** Issues a single-use 12-character pairing code locally or on a connected remote machine. */
export async function requestPhonePairing(
  args: { machineName: string; machine?: string },
  options: SocketCallOptions = {}
): Promise<PhonePairingDto> {
  const payload = args.machine
    ? { machineName: args.machineName, machine: args.machine }
    : { machineName: args.machineName };
  return await socketClient.call<PhonePairingDto>('phone', 'pairing', payload, options);
}

/** Lists paired phones locally or on a connected remote machine via .NET `phone/devices`. */
export async function listPhoneDevices(
  machine?: string,
  options: SocketCallOptions = {}
): Promise<{ devices: PhoneDeviceDto[] }> {
  const payload = machine ? { machine } : {};
  return await socketClient.call<{ devices: PhoneDeviceDto[] }>('phone', 'devices', payload, options);
}

/** Revokes a paired phone locally or on a connected remote machine via .NET `phone/revoke`. */
export async function revokePhoneDevice(
  deviceId: string,
  machine?: string,
  options: SocketCallOptions = {}
): Promise<{ revoked: boolean }> {
  const payload = machine ? { deviceId, machine } : { deviceId };
  return await socketClient.call<{ revoked: boolean }>('phone', 'revoke', payload, options);
}
