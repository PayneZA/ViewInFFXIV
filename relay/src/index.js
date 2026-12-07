// Matinee's sync relay: passes watch-together messages between the players in a party.
//
// It knows nothing about what is watched. Players derive the room number and an encryption key from their party's
// invite link, which the relay never sees: messages arrive encrypted and are passed on as they are, to everyone else
// in the same room. Nothing is stored or logged.
//
//   GET /v1/rooms/<32 hex>   (WebSocket)   join a room
//   client -> relay   "ping"               answered "pong" without waking the room (keeps the connection open)
//   client -> relay   any other text       passed to the other players in the room
//   relay -> client   {"sys":"peers","n":N}  players connected to the room, you included (on every join and leave)

import { DurableObject } from "cloudflare:workers";

const MaxMessage = 8 * 1024; // characters; real messages are a few hundred
const MaxPeers = 32; // a party is a handful of friends
const Window = 10_000; // ms
const MaxPerWindow = 60; // messages per socket per window

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const room = /^\/v1\/rooms\/([0-9a-f]{32})$/.exec(url.pathname);
    if (!room) {
      return url.pathname === "/"
        ? new Response("Matinee sync relay\n", { headers: { "content-type": "text/plain" } })
        : new Response("Not found\n", { status: 404 });
    }

    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket")
      return new Response("Expected a WebSocket\n", { status: 426 });

    return env.ROOMS.get(env.ROOMS.idFromName(room[1])).fetch(request);
  },
};

export class Room extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    // Keepalives are answered by the runtime: the room stays asleep and nothing is billed for them.
    ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"));
  }

  async fetch() {
    if (this.ctx.getWebSockets().length >= MaxPeers)
      return new Response("This room is full\n", { status: 429 });

    const [client, server] = Object.values(new WebSocketPair());
    this.ctx.acceptWebSocket(server);
    server.serializeAttachment({ start: Date.now(), count: 0 });
    this.announcePeers();
    return new Response(null, { status: 101, webSocket: client });
  }

  async webSocketMessage(ws, message) {
    if (typeof message !== "string" || message.length > MaxMessage) {
      ws.close(1009, "Message too big");
      return;
    }

    const rate = ws.deserializeAttachment() ?? { start: 0, count: 0 };
    const now = Date.now();
    if (now - rate.start > Window) {
      rate.start = now;
      rate.count = 0;
    }

    if (++rate.count > MaxPerWindow) {
      ws.close(1008, "Too many messages");
      return;
    }

    ws.serializeAttachment(rate);
    for (const other of this.ctx.getWebSockets()) {
      if (other !== ws) {
        try {
          other.send(message);
        } catch {
          // closing: it drops out on its own
        }
      }
    }
  }

  async webSocketClose(ws, code) {
    try {
      ws.close(code >= 1000 && code < 5000 && ![1004, 1005, 1006, 1015].includes(code) ? code : 1000, "Bye");
    } catch {
      // already closed
    }

    this.announcePeers(ws);
  }

  async webSocketError(ws) {
    this.announcePeers(ws);
  }

  announcePeers(leaving) {
    const peers = this.ctx.getWebSockets().filter(w => w !== leaving);
    const text = JSON.stringify({ sys: "peers", n: peers.length });
    for (const ws of peers) {
      try {
        ws.send(text);
      } catch {
        // closing
      }
    }
  }
}
