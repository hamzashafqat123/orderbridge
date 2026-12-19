<#
.SYNOPSIS
  Sends a signed Shopify-style order webhook to OrderBridge.

.EXAMPLE
  .\scripts\send-webhook.ps1
  .\scripts\send-webhook.ps1 -File samples\order.json -Secret dev-only-webhook-secret
#>
param(
    [string]$File = (Join-Path $PSScriptRoot "..\samples\order.json"),
    [string]$Url = "http://localhost:8202/webhooks/orders",
    [string]$Secret = $(if ($env:SHOP__WEBHOOKSECRET) { $env:SHOP__WEBHOOKSECRET } else { "dev-only-webhook-secret" }),
    [string]$WebhookId = [guid]::NewGuid().ToString()
)

$body = [System.IO.File]::ReadAllBytes((Resolve-Path $File))
$hmac = New-Object System.Security.Cryptography.HMACSHA256 (, [System.Text.Encoding]::UTF8.GetBytes($Secret))
$signature = [Convert]::ToBase64String($hmac.ComputeHash($body))

$response = Invoke-WebRequest -Uri $Url -Method Post -Body $body -ContentType "application/json" -UseBasicParsing -Headers @{
    "X-Shop-Hmac-Sha256" = $signature
    "X-Shop-Webhook-Id"  = $WebhookId
}
"HTTP $($response.StatusCode)"
$response.Content
