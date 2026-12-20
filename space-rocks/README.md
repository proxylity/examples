# Serverless Space Rocks

A single-room proof of concept for a serverless multiplayer Space Rocks game.

![Overview](images/overview.png)

## Current architecture

A game Proxylity UDP listener fans each client packet to:

- A FIFO-free SQS queue, which supplies input to the long-running game-loop Lambda.
- A responder Lambda, which reads the latest state from Valkey and returns it to the client.

The desktop MonoGame client first joins a separate lobby listener. A lobby
Lambda stores short-lived presence in DynamoDB, starts a game when ten clients
are present or when at least two have waited one minute, and returns generated
player IDs and tokens. Clients switch automatically into game mode and rejoin
the lobby after game over.

```mermaid
flowchart LR
  C[MonoGame clients]

  LL[Proxylity lobby listener]
  GL[Proxylity game listener]

  LF[Lobby Lambda]
  DT[(DynamoDB lobby presence)]
  GLo[Game-loop Lambda]
  Q[SQS game input queue]
  GR[Game responder Lambda]
  VK[(Valkey game state)]

  C -->|heartbeats / assignment responses| LL
  LL --> LF
  LF <--> DT
  LF -->|async invoke after match starts| GLo

  C -->|signed inputs / state replies| GL
  GL --> Q
  GL <--> GR
  Q --> GLo
  GLo --> VK
  VK --> GR
```

The lobby is a single shared DynamoDB-backed presence pool. The game path is
the existing per-game loop: UDP input is fanned out to SQS and the state
responder, while active state is stored in Valkey.

The root `template.yaml` is the supported deployment entry point.

## Prerequisites

- An active Proxylity UDP Gateway subscription.
- A Valkey/ElastiCache endpoint reachable from the Lambda VPC.
- .NET 10.
- Docker running under Linux/WSL for NativeAOT packaging with `sam build`.
- AWS SAM CLI and AWS credentials.

## Deploy

Run from Linux or WSL because the Lambda binaries target `linux-x64` NativeAOT:

```bash
source scripts/configure.sh

sam build --template-file template.yaml
sam deploy \
  --template-file .aws-sam/build/template.yaml \
  --stack-name space-rocks-single-room \
  --capabilities CAPABILITY_AUTO_EXPAND CAPABILITY_IAM \
  --parameter-overrides \
  "ValkeyConnectionString=$VALKEY_CONNECTION_STRING" \
  "VpcId=$VPC_ID" \
  "VpcCidr=$VPC_CIDR" \
  "VpcSubnetIds=$VPC_SUBNET_IDS" \
  "VpcSecurityGroupIds=$VPC_SECURITY_GROUP_IDS" \
  --resolve-s3
```

The configuration script requires the AWS CLI and `jq`. It lists the
ElastiCache Serverless Valkey caches in `AWS_REGION` (default `us-west-2`),
prompts when more than one exists, and exports the cache endpoint, VPC ID,
VPC CIDR, subnet IDs, and security group IDs. To select a region and known
cache without relying on shell exports:

```bash
source scripts/configure.sh AWS_REGION=us-west-2
source scripts/configure.sh AWS_REGION=us-west-2 my-cache-name
```

To select a known cache without a prompt in the current/default region:

```bash
source scripts/configure.sh my-cache-name
```

The selected cache security groups must allow inbound traffic on the Valkey
port from the Lambda functions. Confirm that rule before deploying.

Capture the outputs:

```bash
aws cloudformation describe-stacks \
  --stack-name space-rocks-single-room \
  --query 'Stacks[0].Outputs' \
  > outputs.json
```

## Run the client

The lobby starts a game when:

- Ten clients are present, or
- Two or more clients are present and the oldest has waited at least one minute.

Presence heartbeats are sent every second. A client missing heartbeats for 10
seconds is removed from the next lobby scan. Run the client once per player:

```bash
LOBBY_ENDPOINT=$(jq -r '.[] | select(.OutputKey=="LobbyEndpoint") | .OutputValue' outputs.json)
GAME_ENDPOINT=$(jq -r '.[] | select(.OutputKey=="Endpoint") | .OutputValue' outputs.json)

dotnet run --project src/space-rocks -- \
  --lobby-endpoint "$LOBBY_ENDPOINT" \
  --game-endpoint "$GAME_ENDPOINT"
```

Each client generates a stable 16-byte identity for the life of the process.
For reproducible testing, provide one with `--client-id <16-byte base64 value>`.
When a game ends, the client waits five seconds and automatically rejoins the
lobby. Use a separate terminal/client window for each participant.

## Observe the game loop

The lobby starts the game loop automatically. To follow it:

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

Use the left/right arrow keys to rotate, up to thrust, and space to shoot. Escape closes the client.

The window title displays two smoothed latency values:

- **RTT**: time from sending the client input packet to receiving the responder's
  state reply. The responder echoes the request's client tick in the reply.
- **Input**: time from the most recent applied client input tick to receiving a
  state containing that tick. The game loop records each player's latest valid
  applied input in the state.

Both values are local client-clock measurements, so they do not require clock
synchronization with Lambda. `Input` remains `--` until an input has been
accepted by the game loop.

During play, the client shows score, players alive, remaining rocks, remaining
time, and both latency values in a compact HUD. A server-authoritative 3-2-1
countdown freezes physics at game start; after it, thruster and impact particles
add feedback without changing gameplay. Final placement is shown in a centered
results overlay before the client returns to the lobby.

## Lobby observability

To inspect lobby presence and assignments, tail the lobby Lambda log group:

```bash
LOBBY_ARN=$(jq -r '.[] | select(.OutputKey=="LobbyFunctionArn") | .OutputValue' outputs.json)
LOBBY_NAME=$(aws lambda get-function-configuration \
  --function-name "$LOBBY_ARN" \
  --region "${AWS_REGION:-us-west-2}" \
  --query FunctionName \
  --output text)

aws logs tail "/aws/lambda/$LOBBY_NAME" \
  --follow --since 10m --format short \
  --region "${AWS_REGION:-us-west-2}"
```

## Current limitations

- One shared lobby; no room selection, chat, or matchmaking preferences.
- Clients must keep heartbeats flowing to remain present.
- No interpolation, client prediction, score persistence, or replay storage.
- The responder returns the full game state without fog of war.
