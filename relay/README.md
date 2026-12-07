# Matinee sync relay

A Cloudflare Worker that lets the players in a Matinee party keep a shared video link in step. It only passes
messages along: each one arrives encrypted (AES-GCM, with a key the players take from their party's invite) and goes
to the other players in the same room as it is. It never sees the links or what anyone watches, and it stores nothing (like any server, it sees the IP
addresses players connect from).

- `GET /v1/rooms/<32 hex>` (WebSocket): join a room. The room number is derived from the party's invite as well.
- A client's `ping` is answered `pong` by Cloudflare without waking the room.
- The relay tells everyone in a room how many are connected: `{"sys":"peers","n":N}`.
- Limits: 32 players a room, 8 KB a message, 60 messages per 10 s per player.

The message format is described at the top of `ViewInFFXIV.Host/PartySync.cs`.

## Run it

```
npm install
npx wrangler dev      # local, on http://127.0.0.1:8787
npx wrangler login    # once
npx wrangler deploy
```

`wrangler.jsonc` deploys to a workers.dev address. To use a domain of your own instead, add
`"routes": [{ "pattern": "relay.example.com", "custom_domain": true }]` and set `"workers_dev": false`. Everyone in the
party then enters the relay's https:// address in Matinee's Settings, under Video links with the party.

It runs on the Workers free plan (a SQLite-backed Durable Object per room, using WebSocket hibernation). Past the free
plan's daily limits, Cloudflare refuses further requests until the next day rather than charging.
