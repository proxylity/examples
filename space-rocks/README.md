# Serverless Space Rocks

Most multiplayer games put their networking and simulation in an always-on game server. Space Rocks explores a different design: **a server-authoritative real-time game using UDP at the edge and serverless services for the game backend.**

Proxylity receives player input over UDP and queues it in SQS for a match-scoped game-loop Lambda. The game loop advances the authoritative world, then independently publishes state snapshots to an SNS-backed Proxylity PacketSource. Proxylity converts each entry in a published snapshot envelope into a UDP packet for its player.

This is serverless by composition, not by pretending the simulation is stateless or instantaneous. The game loop runs continuously while a match is active. SQS carries client input, while the PacketSource delivers snapshots without waiting for another client request. Proxylity handles UDP ingress and delivery; the game code does not own public UDP sockets or client connections.

The lobby uses DynamoDB for player presence, assignments, and persistent leaderboard scores. Players can chat while they wait, then automatically join a match when the shared lobby's player-count and wait-time rules are met.

## Overview

![Overview](images/overview.png)

## Architecture

![Architecture: Proxylity routes lobby and game UDP traffic. The game loop consumes SQS input and publishes 20 Hz state snapshots through an SNS PacketSource.](images/architecture.svg)

## The Game's Packet Paths

Client input and server state use independent paths:

1. **Input path:** the game listener writes signed client input to SQS for the match's game-loop Lambda.
2. **State path:** the simulation publishes an SNS envelope containing one outbound PacketSource message per connected player.

The input path uses an SQS standard queue as a fair queue. Proxylity extracts the player ID from byte 4 of each packet and uses it as the message group ID, helping SQS distribute queue time fairly among players. This does not guarantee message ordering.

The paths are independent. State delivery does not wait for an input packet and therefore continues at a steady rate even when input packets are delayed. The game loop authenticates each input before remembering that player's PacketSource return address.

The simulation runs at 60 updates per second and publishes the completed full game state at 20 updates per second. A one-slot, latest-value handoff keeps SNS latency from blocking or accumulating behind the simulation. It validates each input's game ID, player ID, and HMAC signature. The simulation runs for at most five minutes, or until the match ends sooner. The lobby starts it asynchronously when a match is formed.

This gives the game a continuously advancing authoritative simulation during active play without keeping a game-server fleet running between matches.

## How It Works

### Lobby, Chat, and Matchmaking

1. Each client sends a heartbeat containing a stable 16-byte identity to the lobby listener.
2. The lobby Lambda stores waiting clients in DynamoDB with a short expiration. Players can exchange chat messages and view the persistent leaderboard while waiting.
3. Players choose **Ready** when they want to play. A match starts automatically when ten players are ready, or when at least two are ready and the oldest has been ready for ten seconds. Players who are not ready stay in the lobby.
4. The lobby generates a game ID, player IDs, and per-player signing tokens, then asynchronously invokes the game-loop Lambda.
5. Waiting clients receive their assignment and switch to the game endpoint.

The shared lobby runs one match at a time. Matchmaking uses the fixed player-count and wait-time rules above; there are no rooms, preferences, or skill-based criteria.

Presence heartbeats are sent every second. A client that misses heartbeats for 10 seconds is removed from the next lobby scan. After a game, the client waits five seconds and returns to the lobby not ready.

When a match ends, its final player scores are added to the persistent DynamoDB leaderboard, ranked by cumulative score. The lobby shows the top five. Chat is available in the lobby: the five most recent messages are shown and expire after five minutes. Lobby replies piggyback on heartbeats; chat sends are retried until acknowledged.

#### Lobby packets

Lobby UDP packets use a binary format. Each starts with a one-byte type and a one-byte version (`1`); multibyte integers are little-endian. Names and messages are printable ASCII prefixed by a one-byte length. Client IDs and player tokens are 16 raw bytes; chat IDs are 16-byte UUIDs in network byte order.

| Type | Payload after type and version |
|---|---|
| `0x01` client update | Flags (one byte: ready `1`, rejoin `2`, chat present `4`), client ID, sequence (`int64`), game ID (`uint32`), name, and, if present, chat ID and message. |
| `0x81` lobby status | Sequence (`int64`), ready count (`byte`), wait seconds (`uint32`), flags (`1` means chat acknowledgment), optional acknowledged chat ID, chat count (`byte`) and name/message pairs, then leaderboard count (`byte`) and name/score (`int64`) pairs. |
| `0x82` game assignment | Sequence (`int64`), game ID (`uint32`), player ID (`byte`), and player token. |

Names have at most 16 bytes, messages 80 bytes, and each status contains at most five chat messages and five leaderboard entries. The largest status packet is 649 bytes. Client and lobby must use the same protocol version.

Run the protocol checks with `dotnet run --project tests/lobby-protocol`.

### Game Play

Each match takes place in a 100-by-100 wraparound arena. Players rotate, thrust, and shoot; collisions eliminate players, and shots break rocks into smaller rocks. The server determines movement, collisions, scores, and final placement. A match runs for up to five minutes and can end sooner when no more than one player remains.

The arena outline marks the wrap boundary; objects are drawn across opposite edges as they cross it, and wrap when their centers cross it.
Run `dotnet run --project tests/arena-wrapping` to check the edge and corner copies.

Run `dotnet run --project tests/game-loop/game-loop-checks.csproj` to check that the simulation's winner status and elapsed time reach the final snapshot, with a timestamp newer than the preceding playing state.

The PacketSource publishes the full game state without filtering it to a player's perspective. Client-to-server input and server-to-client state updates both use UDP, so packets can be lost or arrive out of order. The client drains available state packets, keeps the newest `currentMillis` value, and discards updates that are not newer than the last applied state.

### Client

The MonoGame client renders the authoritative state it receives from the server. During play it shows:

- Score, alive-player count, remaining rocks, and time remaining.
- A per-match score panel.
- Final placement and match results.
- Smoothed input-to-state latency.
- A server-authoritative 3-2-1 countdown.
- Thruster and impact particles.
- Lobby chat and the persistent leaderboard between matches.

The client sends one input packet per update at 20 updates per second and renders the server-authoritative state snapshots it receives. The game loop, not the client, owns the simulation.

## Prerequisites

- An active Proxylity UDP Gateway Pro or Enterprise subscription, because Packet Sources are not available on the Free plan.
- .NET 10.
- Docker running under Linux/WSL for NativeAOT packaging with `sam build`.
- AWS SAM CLI and AWS credentials.

## Deploy

Run the deployment from Linux or WSL because the Lambda binaries target `linux-x64` NativeAOT.

The Lambda functions are not attached to your VPC. They use standard regional AWS endpoints for SQS, SNS, and DynamoDB, authorized through IAM; no VPC configuration or interface endpoints are required.

### 1. Build and deploy

```bash
sam build --template-file template.yaml
sam deploy \
  --template-file .aws-sam/build/template.yaml \
  --stack-name space-rocks-single-room \
  --capabilities CAPABILITY_AUTO_EXPAND CAPABILITY_IAM \
  --resolve-s3
```

The root [template.yaml](template.yaml) is the supported deployment entry point.

### 2. Save the stack outputs

```bash
aws cloudformation describe-stacks \
  --stack-name space-rocks-single-room \
  --query 'Stacks[0].Outputs' \
  > outputs.json
```

## Run the Client

Run one client for each player:

```bash
LOBBY_ENDPOINT=$(jq -r '.[] | select(.OutputKey=="LobbyEndpoint") | .OutputValue' outputs.json)
GAME_ENDPOINT=$(jq -r '.[] | select(.OutputKey=="Endpoint") | .OutputValue' outputs.json)

dotnet run --project src/space-rocks -- \
  --lobby-endpoint "$LOBBY_ENDPOINT" \
  --game-endpoint "$GAME_ENDPOINT"
```

The client saves a random 16-byte identity locally for leaderboard scores. Concurrent clients on the same machine use separate identity slots. To supply an identity or display name explicitly, append:

```bash
--client-id <16-byte-base64-value> --name "Player name"
```

Names are limited to 16 printable ASCII characters; without `--name`, a name is derived from the identity. Chat accepts up to 80 printable ASCII characters per message. The identity is not an authenticated account.

Controls:

| Key | Action |
|---|---|
| Left / Right arrows | Rotate |
| Up arrow | Thrust |
| Space | Shoot |
| R or Ready button | Toggle ready in the lobby |
| Enter | Open chat or send a message |
| Escape | Close chat input, or close the client |

## Observe the Game

The lobby starts the game loop automatically. Tail its logs with:

```bash
GAME_LOOP_ARN=$(jq -r '.[] | select(.OutputKey=="GameLoopFunctionArn") | .OutputValue' outputs.json)
GAME_LOOP_NAME=$(aws lambda get-function-configuration \
  --function-name "$GAME_LOOP_ARN" \
  --region "${AWS_REGION:-us-west-2}" \
  --query FunctionName \
  --output text)

aws logs tail "/aws/lambda/$GAME_LOOP_NAME" \
  --follow \
  --since 10m \
  --format short \
  --region "${AWS_REGION:-us-west-2}"
```

Tail lobby presence and assignment activity with:

```bash
LOBBY_ARN=$(jq -r '.[] | select(.OutputKey=="LobbyFunctionArn") | .OutputValue' outputs.json)
LOBBY_NAME=$(aws lambda get-function-configuration \
  --function-name "$LOBBY_ARN" \
  --region "${AWS_REGION:-us-west-2}" \
  --query FunctionName \
  --output text)

aws logs tail "/aws/lambda/$LOBBY_NAME" \
  --follow \
  --since 10m \
  --format short \
  --region "${AWS_REGION:-us-west-2}"
```

The client shows the **Input** latency: time from the most recent applied input tick to receiving a state containing that tick.

It uses the client's game clock, so the client and Lambda clocks do not need to be synchronized. `Input` remains `--` until the game loop accepts an input.

## Design Boundaries

- The lobby is shared and matchmaking follows fixed start rules; there is no room selection or player preference system.
- Clients must continue sending heartbeats to remain present.
- The client renders received snapshots directly; there is no interpolation or client prediction.
- The PacketSource publishes the full game state to every connected player, with no fog of war or per-player filtering.
- Match history and replays are not persisted.

## Clean Up

Deleting the stack also deletes the chat and leaderboard tables and their contents.

```bash
sam delete --stack-name space-rocks-single-room
```
