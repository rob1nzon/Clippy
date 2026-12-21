import { createHmac, randomBytes } from "node:crypto"
const key = "__CLIPPY_KEY__"

export const Clippy = async ({ client, directory }) => {
  const waiting = new Map()
  async function forward(event) {
    const p = event.properties
    const session = p?.sessionID
    if (!session) return
    if (event.type === "permission.replied") {
      waiting.get(p.requestID ?? p.permissionID)?.abort()
      return
    }
    const approval = ["permission.asked", "permission.updated"].includes(event.type)
    if (!approval && !["session.idle", "session.status", "session.error"].includes(event.type)) return
    if (approval && (!p.id || waiting.has(p.id))) return
    const state = approval ? "approval" : event.type === "session.error" ? "error" :
      event.type === "session.idle" || p.status?.type === "idle" ? "done" : "running"
    const text = approval ? JSON.stringify(p, null, 2) : event.type
    const controller = new AbortController()
    if (approval) waiting.set(p.id, controller)
    const nonce = randomBytes(32).toString("hex")
    try {
      const response = await fetch("http://127.0.0.1:19876/v1/events", {
        method: "POST", redirect: "error", signal: AbortSignal.any([controller.signal, AbortSignal.timeout(95000)]),
        headers: {"Content-Type":"application/json", Authorization:"Bearer " + key.slice(0,64), "X-Clippy-Nonce":nonce},
        body: JSON.stringify({session, directory, state, text})
      })
      if (!approval || response.status !== 200 || controller.signal.aborted) return
      const body = await response.text()
      const signature = createHmac("sha256", key.slice(64)).update(nonce + body).digest("hex")
      if (signature !== response.headers.get("X-Clippy-Signature")) return
      const {decision, comment} = JSON.parse(body)
      if (!["allow","deny"].includes(decision) || controller.signal.aborted) return
      if (event.type === "permission.asked" && client._client?.post) {
        const reply = decision === "allow" ? "once" : "reject"
        const result = await client._client.post({
          url: "/permission/{requestID}/reply", path: {requestID: p.id}, query: {directory},
          headers: {"Content-Type": "application/json"},
          body: {reply, ...(reply === "reject" && comment ? {message: comment} : {})}
        })
        if (!result.error || controller.signal.aborted) return
      }
      if (comment) {
        // Legacy SDK can only send a decision. Leave this request in the terminal.
        console.warn("Clippy: this OpenCode version cannot forward comments")
        return
      }
      await client.postSessionIdPermissionsPermissionId({
        path: {id: session, permissionID: p.id}, query: {directory},
        body: {response: decision === "allow" ? "once" : "reject"}
      })
    } finally { if (approval) waiting.delete(p.id) }
  }
  return {event: async ({event}) => { void forward(event).catch(() => {}) }}
}
