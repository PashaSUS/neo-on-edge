import * as signalR from '@microsoft/signalr'
import { endpointBase } from './utils'

const HUB_URL = endpointBase(import.meta.env.VITE_HUB_URL, '/hub')
const MAX_RETRY_MS = 30_000

type Group = { subscribe: string; unsubscribe: string; args: string[]; users: number }

const groups = new Map<string, Group>()
let connection: signalR.HubConnection | null = null
let starting: Promise<void> | null = null

function getHub() {
  if (connection) return connection
  connection = new signalR.HubConnectionBuilder()
    .withUrl(HUB_URL)
    .withAutomaticReconnect({ nextRetryDelayInMilliseconds: ({ previousRetryCount }) => Math.min(MAX_RETRY_MS, 1_000 * 2 ** Math.min(previousRetryCount, 5)) })
    .configureLogging(signalR.LogLevel.Error)
    .build()
  // The server forgets group membership when a connection drops.
  connection.onreconnected(joinAll)
  return connection
}

/** Resolves once connected. Live data is an extra, so a server that is away is retried quietly. */
function ensureStarted(): Promise<void> {
  const hub = getHub()
  if (hub.state === signalR.HubConnectionState.Connected) return Promise.resolve()
  starting ??= (async () => {
    for (let attempt = 0; groups.size > 0 && hub.state === signalR.HubConnectionState.Disconnected; attempt++) {
      try {
        await hub.start()
        joinAll()
      } catch {
        await new Promise(resolve => setTimeout(resolve, Math.min(MAX_RETRY_MS, 2_000 * 2 ** Math.min(attempt, 4))))
      }
    }
  })().finally(() => { starting = null })
  return starting
}

function joinAll() {
  for (const group of groups.values()) call(group.subscribe, group.args)
}

function call(method: string, args: string[]) {
  const hub = getHub()
  if (hub.state === signalR.HubConnectionState.Connected) hub.invoke(method, ...args).catch(console.warn)
}

/** Joins a server group and listens to an event. Several components can share a group; the last one out leaves it. */
export function subscribe<T>(
  subscribeMethod: string, unsubscribeMethod: string, event: string, args: string[], onMessage: (data: T) => void,
): () => void {
  const hub = getHub()
  const key = [subscribeMethod, ...args].join('|')
  const listener = (raw: unknown) => {
    try {
      onMessage((typeof raw === 'string' ? JSON.parse(raw) : raw) as T)
    } catch (error) {
      console.warn(`Ignored a malformed ${event} message`, error)
    }
  }

  hub.on(event, listener)
  const group = groups.get(key)
  if (group) {
    group.users++
  } else {
    groups.set(key, { subscribe: subscribeMethod, unsubscribe: unsubscribeMethod, args, users: 1 })
    if (hub.state === signalR.HubConnectionState.Connected) call(subscribeMethod, args)
    else void ensureStarted()
  }

  return () => {
    hub.off(event, listener)
    const current = groups.get(key)
    if (!current || --current.users > 0) return
    groups.delete(key)
    call(unsubscribeMethod, args)
  }
}
