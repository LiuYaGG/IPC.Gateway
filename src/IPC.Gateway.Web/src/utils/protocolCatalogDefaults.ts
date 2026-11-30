import type { DeviceConfig, GatewayConnectionParameterDefinition, GatewayProtocolCatalogItem, PlcConnection } from '../api'
import { applyProtocolDefaults } from './deviceDefaults'

export function applyCatalogProtocol(device: DeviceConfig, item: GatewayProtocolCatalogItem) {
  const switchingPlugin = item.protocol === 'Plugin' &&
    (device.protocol !== item.protocol || device.connection.driverId !== item.driverId)
  applyProtocolDefaults(device, item.protocol)
  if (switchingPlugin) {
    // Each plugin owns its endpoint, station and driver-specific settings, even though
    // the host represents all of them with the same Plugin protocol identifier.
    device.connection.host = ''
    device.connection.port = 0
    device.connection.rack = 0
    device.connection.slot = 0
    device.connection.transport = 'Tcp'
    device.connection.driverOptionsJson = '{}'
  }
  device.connection.protocol = item.protocol
  device.connection.driverId = item.builtIn ? '' : item.driverId
  applyConnectionParameterDefaults(device.connection, item.parameters, switchingPlugin)
}

export function applyConnectionParameterDefaults(
  connection: DeviceConfig['connection'],
  parameters: GatewayConnectionParameterDefinition[],
  switchingPlugin = false
) {
  for (const parameter of parameters) {
    if (!parameter.key || parameter.defaultValue === '') continue
    // Network Modbus options are optional overrides. Missing values, especially
    // Unit ID and word order, can intentionally inherit legacy connection fields.
    if (isNetworkModbus(connection.protocol) && parameter.key.startsWith('driverOptions.modbus')) continue
    applyConnectionParameterDefault(connection, parameter, switchingPlugin)
  }
}

function applyConnectionParameterDefault(
  connection: DeviceConfig['connection'],
  parameter: GatewayConnectionParameterDefinition,
  switchingPlugin: boolean
) {
  const value = parameter.key === 'driverOptions.finsDataFormat'
    ? (connection.wordOrder === 'LowWordFirst' ? 'CDAB' : 'ABCD')
    : parseParameterDefault(parameter)
  if (parameter.key.startsWith('driverOptions.')) {
    const optionKey = parameter.key.slice('driverOptions.'.length)
    const options = readDriverOptionsJson(connection.driverOptionsJson)
    if (shouldApplyParameterDefault(options[optionKey], parameter)) {
      options[optionKey] = value
      connection.driverOptionsJson = JSON.stringify(options)
    }
    return
  }

  const connectionRecord = connection as unknown as Record<string, unknown>
  if ((switchingPlugin && ['port', 'rack', 'slot', 'transport', 'wordOrder'].includes(parameter.key)) ||
      shouldApplyParameterDefault(connectionRecord[parameter.key], parameter)) {
    connectionRecord[parameter.key] = value
  }
}

function shouldApplyParameterDefault(currentValue: unknown, parameter: GatewayConnectionParameterDefinition) {
  if (currentValue === undefined || currentValue === null || currentValue === '') return true
  if (typeof currentValue === 'number' && currentValue === 0 && (parameter.min ?? 1) <= 0) return false
  return typeof currentValue === 'number' && currentValue === 0 && parameter.defaultValue !== '0'
}

function parseParameterDefault(parameter: GatewayConnectionParameterDefinition) {
  const type = (parameter.parameterType || '').toLowerCase()
  if (type === 'number') {
    const value = Number(parameter.defaultValue)
    return Number.isFinite(value) ? value : undefined
  }
  if (type === 'switch') {
    const value = parameter.defaultValue.toLowerCase()
    return value === 'true' || value === '1'
  }
  return parameter.defaultValue
}

export function isNetworkModbus(protocol: string) {
  return protocol === 'ModbusTcp' || protocol === 'ModbusUdp'
}

export function effectiveModbusUnitId(connection: PlcConnection, options = readDriverOptionsJson(connection.driverOptionsJson)) {
  const explicit = options[findDriverOptionKey(options, 'modbusUnitId')]
  if (explicit !== undefined && explicit !== null && explicit !== '') return Number(explicit)
  return Math.max(1, Math.min(247, connection.rack || 1))
}

export function findDriverOptionKey(options: Record<string, unknown>, name: string) {
  return Object.keys(options).find(key => key.toLowerCase() === name.toLowerCase()) ?? name
}

export function readDriverOptionsJson(json: string) {
  try {
    const parsed = JSON.parse(json || '{}')
    return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? (parsed as Record<string, unknown>) : {}
  } catch {
    return {}
  }
}
