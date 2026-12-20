# JomaV4 API

ASP.NET Core API for the Flutter app. The initial skeleton provides versioned `/api/v1` routes, Redis-backed single-use phone OTPs and sessions, request/response HMAC signing, app-version enforcement, and FCM device-token registration.

## Run locally

Requires .NET 10 SDK and Docker:

```powershell
docker compose up -d redis
dotnet run --launch-profile http
```

The development launch profile listens on `http://localhost:5000`. In development, request an OTP for an E.164 phone number and enter `123456`. OTP values are never returned by the API.

## Modes and production configuration

`Auth:Mode` is `Development` only in `appsettings.Development.json`; production defaults to `Production`. The development delivery adapter does not send SMS. Production OTP delivery is intentionally unconfigured and returns `503` until an `IOtpDelivery` implementation is supplied.

Before deploying, configure secrets and deployment-specific values outside source control:

- `Auth__Mode=Production`
- `Auth__OtpHashKey` with at least 32 bytes of cryptographically random secret material
- `Redis__ConnectionString` pointing to an authenticated, TLS-protected Redis service
- `Cors__AllowedOrigins__0` and any additional allowed Flutter web origins
- `AppVersion__MinimumSupportedVersion`, `AppVersion__LatestVersion`, and `AppVersion__UpdateUrl`
- A production SMS implementation of `IOtpDelivery`
- An FCM-backed implementation of `IPushNotificationProvider`

Do not expose the development Redis instance publicly. `docker-compose.yml` binds Redis to loopback for local development only. Production must terminate HTTPS at the API or a trusted reverse proxy.

## Routes

- `GET /api/v1/health`
- `GET /api/v1/app-version` returns minimum/latest app versions and an update URL.
- `POST /api/v1/auth/otp` requests a one-time code.
- `POST /api/v1/auth/verify` consumes the active OTP and returns a random session token and per-session signing key.
- `GET /api/v1/me` returns the signed-in phone number.
- `POST /api/v1/auth/logout` revokes the session.
- `POST /api/v1/push/devices` stores the authenticated device's FCM token.

OTP verification is rate-limited per client IP and locks a code after five incorrect attempts. Redis atomically compares and consumes valid codes, preventing concurrent reuse.

All routes below `/api/v1` except the OTP exchange, health, and app-version endpoints require HMAC request signing. Requests use the canonical format documented in the [Flutter README](../jomav4-app/README.md#api-signing). Authenticated responses are signed over their status, request nonce, and raw response body. Timestamps have a five-minute clock-skew window and nonces are stored in Redis until the request timestamp expires.

App builds must send `X-App-Version`. Requests below the configured minimum receive HTTP `426 Upgrade Required`; the version endpoint remains available so the app can show an update prompt.
