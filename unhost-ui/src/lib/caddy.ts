import { request } from './auth'

export interface RouteStatus {
  configured: boolean
  hostname: string | null
  port: number | null
  dnsAddresses: string[]
  dnsError: string | null
  portError: string | null
  certificateError: string | null
  httpStatus: number | null
}

async function send(swarmId: string, path: string, init: RequestInit) {
  const response = await request('caddy' + path + '?' + new URLSearchParams({ swarmId }), init, 60_000)
  if (!response.ok) {
    const problem = await response.json().catch(() => null)
    throw new Error(response.status === 401 ? 'Your session expired. Sign in again.'
      : problem?.detail || 'Unable to reach Caddy. Check the ingress service and retry.')
  }
  return response
}

export async function getRoute(swarmId: string, name: string, signal: AbortSignal): Promise<RouteStatus> {
  const response = await send(swarmId, '/' + encodeURIComponent(name), { signal })
  const data = await response.json()
  if (typeof data?.configured !== 'boolean' || !Array.isArray(data.dnsAddresses) ||
    (data.configured && (typeof data.hostname !== 'string' || !Number.isInteger(data.port)))) {
    throw new Error('UnHost returned an unexpected route response.')
  }
  return data
}

export function saveRoute(swarmId: string, name: string, hostname: string, port: number, serviceId?: string) {
  return send(swarmId, '', {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ name, hostname, port, ...(serviceId ? { serviceId } : {}) }),
  })
}

export function removeRoute(swarmId: string, name: string, serviceId?: string) {
  const params = new URLSearchParams({ swarmId })
  if (serviceId) params.set('serviceId', serviceId)
  return request('caddy/' + encodeURIComponent(name) + '?' + params, { method: 'DELETE' }, 60_000).then(async (response) => {
    if (!response.ok) {
      const problem = await response.json().catch(() => null)
      throw new Error(response.status === 401 ? 'Your session expired. Sign in again.'
        : problem?.detail || 'Unable to reach Caddy. Check the ingress service and retry.')
    }
    return response
  })
}
