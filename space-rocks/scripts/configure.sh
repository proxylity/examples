#!/usr/bin/env bash

CACHE_NAME="${1:-}"
REGION="${AWS_REGION:-${AWS_DEFAULT_REGION:-us-west-2}}"

if [[ "$CACHE_NAME" == AWS_REGION=* ]]; then
  REGION="${CACHE_NAME#AWS_REGION=}"
  CACHE_NAME="${2:-}"
elif [[ "$CACHE_NAME" == AWS_DEFAULT_REGION=* ]]; then
  REGION="${CACHE_NAME#AWS_DEFAULT_REGION=}"
  CACHE_NAME="${2:-}"
fi

for command in aws jq; do
  if ! command -v "$command" >/dev/null 2>&1; then
    echo "ERROR: '$command' is required." >&2
    return 1 2>/dev/null || exit 1
  fi
done

if ! caches_json=$(aws elasticache describe-serverless-caches \
  --region "$REGION" \
  --output json 2>/dev/null); then
  echo "ERROR: Could not list ElastiCache serverless caches in $REGION." >&2
  echo "Check your AWS credentials, region, CLI version, and elasticache:DescribeServerlessCaches permission." >&2
  return 1 2>/dev/null || exit 1
fi

valkey_json=$(jq '[.ServerlessCaches[] | select((.Engine // "" | ascii_downcase) == "valkey")]' <<<"$caches_json")
count=$(jq 'length' <<<"$valkey_json")

if [[ "$count" -eq 0 ]]; then
  echo "ERROR: No ElastiCache Serverless Valkey caches were found in $REGION." >&2
  return 1 2>/dev/null || exit 1
fi

if [[ -n "$CACHE_NAME" ]]; then
  selected=$(jq --arg name "$CACHE_NAME" \
    '[.[] | select(.ServerlessCacheName == $name)]' <<<"$valkey_json")
  if [[ "$(jq 'length' <<<"$selected")" -ne 1 ]]; then
    echo "ERROR: Valkey cache '$CACHE_NAME' was not found in $REGION." >&2
    return 1 2>/dev/null || exit 1
  fi
  selected=$(jq '.[0]' <<<"$selected")
else
  echo "ElastiCache Serverless Valkey caches in $REGION:" >&2
  jq -r \
    'to_entries[] | "\(.key + 1)) \(.value.ServerlessCacheName)  [\(.value.Status // "unknown")]  \(.value.Endpoint.Address // "no endpoint")"' \
    <<<"$valkey_json" >&2

  if [[ "$count" -eq 1 ]]; then
    choice=1
  else
    read -r -p "Select cache [1-$count]: " choice </dev/tty
  fi

  if [[ ! "$choice" =~ ^[0-9]+$ ]] || (( choice < 1 || choice > count )); then
    echo "ERROR: Invalid selection '$choice'." >&2
    return 1 2>/dev/null || exit 1
  fi
  selected=$(jq --argjson index "$((choice - 1))" '.[$index]' <<<"$valkey_json")
fi

name=$(jq -r '.ServerlessCacheName' <<<"$selected")
endpoint=$(jq -r '.Endpoint.Address // empty' <<<"$selected")
port=$(jq -r '.Endpoint.Port // empty' <<<"$selected")
subnets=$(jq -r '(.SubnetIds // []) | join(",")' <<<"$selected")
security_groups=$(jq -r '(.SecurityGroupIds // []) | join(",")' <<<"$selected")

if [[ -z "$endpoint" || -z "$port" || -z "$subnets" || -z "$security_groups" ]]; then
  echo "ERROR: Cache '$name' is missing an endpoint, subnet list, or security group list." >&2
  return 1 2>/dev/null || exit 1
fi

subnet_json=$(aws ec2 describe-subnets \
  --subnet-ids $(tr ',' ' ' <<<"$subnets") \
  --region "$REGION" \
  --output json)
vpc_ids=$(jq -r '[.Subnets[].VpcId] | unique | join(",")' <<<"$subnet_json")
if [[ "$vpc_ids" == *","* || -z "$vpc_ids" ]]; then
  echo "ERROR: Cache '$name' uses subnets from more than one VPC or no VPC." >&2
  return 1 2>/dev/null || exit 1
fi
vpc_cidr=$(aws ec2 describe-vpcs \
  --vpc-ids "$vpc_ids" \
  --region "$REGION" \
  --query 'Vpcs[0].CidrBlock' \
  --output text)

export VALKEY_CONNECTION_STRING="$endpoint:$port,ssl=true"
export VPC_SUBNET_IDS="$subnets"
export VPC_SECURITY_GROUP_IDS="$security_groups"
export VPC_ID="$vpc_ids"
export VPC_CIDR="$vpc_cidr"

echo "Selected Valkey cache: $name" >&2
echo "Endpoint: $VALKEY_CONNECTION_STRING" >&2
echo "Subnets: $VPC_SUBNET_IDS" >&2
echo "Security groups: $VPC_SECURITY_GROUP_IDS" >&2
echo "VPC: $VPC_ID" >&2
echo "VPC CIDR: $VPC_CIDR" >&2
echo "Verify that the selected security groups permit TCP $port from the Lambda." >&2
