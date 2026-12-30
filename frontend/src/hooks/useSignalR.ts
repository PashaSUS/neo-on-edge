import { useEffect, useRef } from 'react'
import { subscribe } from '../lib/signalr'

/** Calls onMessage for each live event of a SignalR group while the component is mounted and enabled. */
export function useSignalR<T>(
  subscribeMethod: string, unsubscribeMethod: string,
  event: string, args: string[],
  onMessage: (data: T) => void,
  enabled = true,
) {
  const callback = useRef(onMessage)
  useEffect(() => { callback.current = onMessage })

  useEffect(() => {
    if (!enabled) return
    return subscribe<T>(subscribeMethod, unsubscribeMethod, event, args, data => callback.current(data))
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [subscribeMethod, unsubscribeMethod, event, enabled, ...args])
}
