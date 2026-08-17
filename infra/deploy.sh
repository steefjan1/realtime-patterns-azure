#!/usr/bin/env bash
# Builds the image in Azure Container Registry and deploys both container apps.
set -euo pipefail

RESOURCE_GROUP="${RESOURCE_GROUP:-rg-realtime-patterns}"
LOCATION="${LOCATION:-westeurope}"
ACR_NAME="${ACR_NAME:-rtpatterns$RANDOM}"
# A unique tag per build. A fixed tag such as :latest leaves an app whose
# template did not otherwise change running the previous image, because
# Container Apps sees no reason to create a revision.
IMAGE_TAG="${IMAGE_TAG:-realtime-patterns:$(date +%Y%m%d%H%M%S)}"

echo "Resource group: $RESOURCE_GROUP"
az group create --name "$RESOURCE_GROUP" --location "$LOCATION" --output none

echo "Container registry: $ACR_NAME"
az acr create --resource-group "$RESOURCE_GROUP" --name "$ACR_NAME" \
  --sku Basic --admin-enabled true --output none

echo "Building image in ACR"
az acr build --registry "$ACR_NAME" --image "$IMAGE_TAG" ./src/RealtimePatterns

LOGIN_SERVER=$(az acr show --name "$ACR_NAME" --query loginServer --output tsv)

# The container apps need registry credentials on the first revision, so pass
# them into the template rather than granting access afterwards.
ACR_USER=$(az acr credential show --name "$ACR_NAME" --query username --output tsv)
ACR_PASS=$(az acr credential show --name "$ACR_NAME" --query "passwords[0].value" --output tsv)

echo "Deploying container apps"
az deployment group create \
  --resource-group "$RESOURCE_GROUP" \
  --template-file ./infra/main.bicep \
  --parameters containerImage="$LOGIN_SERVER/$IMAGE_TAG" \
  --parameters registryServer="$LOGIN_SERVER" \
  --parameters registryUsername="$ACR_USER" \
  --parameters registryPassword="$ACR_PASS" \
  --output none

echo
echo "HTTP, SSE and WebSocket app:"
az deployment group show --resource-group "$RESOURCE_GROUP" --name main \
  --query properties.outputs.httpEndpoint.value --output tsv
echo "gRPC app:"
az deployment group show --resource-group "$RESOURCE_GROUP" --name main \
  --query properties.outputs.grpcEndpoint.value --output tsv

echo
echo "Delete the group when you are finished:"
echo "  az group delete --name $RESOURCE_GROUP"
