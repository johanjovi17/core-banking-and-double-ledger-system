# core-banking-and-double-ledger-system

## Local API and database configuration

The API reads its PostgreSQL connection string from
`ConnectionStrings:DefaultConnection`. In development, configure it with .NET
user secrets:

```sh
dotnet user-secrets --project src/CoreBanking.Api set \
  "ConnectionStrings:DefaultConnection" \
  "Host=localhost;Port=5432;Database=banking_db;Username=banking_user;Password=<your-password>"
```

Alternatively, set the `ConnectionStrings__DefaultConnection` environment
variable. Do not commit credentials.

Docker Compose reads `POSTGRES_PASSWORD` from the process environment or an
ignored `.env` file in the repository root. Set it before starting the database:

```sh
printf 'POSTGRES_PASSWORD=<your-password>\n' > .env
docker compose up -d
```

The temporary database connectivity endpoint is `GET /api/database/check`.
It returns HTTP 200 when PostgreSQL is reachable and HTTP 503 when it is not.

## Development JWT signing key

The JWT issuer, audience, and access-token lifetime are configured in
`appsettings.json`. Store the signing key in development user secrets; generate
at least 32 random bytes and Base64-encode them:

```sh
dotnet user-secrets --project src/CoreBanking.Api set \
  "Jwt:SigningKey" "$(openssl rand -base64 32)"
```

In deployed environments, supply `Jwt__SigningKey` through a secure secret
provider or environment variable. Never commit the signing key.

## Customer registration

`POST /api/auth/register` accepts `FullName`, `Email`, and `Password`. A
successful request returns HTTP 201 with the new user's ID, name, email, and
creation time. Invalid input returns HTTP 400; an email already in use returns
HTTP 409. The server normalizes email addresses, hashes passwords, and assigns
the `Customer` role.

`POST /api/auth/login` accepts an email and password. Valid credentials return a
15-minute JWT access token in `accessToken`, `tokenType` (`Bearer`), and
`expiresIn` (900 seconds); invalid credentials return the same generic HTTP 401
response. For example:

```sh
curl -X POST http://localhost:5290/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"email":"customer@example.com","password":"<your-password>"}'
```

Protect endpoints with `[Authorize]` to require a valid access token.

Successful login also sets an HttpOnly `refreshToken` cookie. The raw refresh
token is URL-safe random data and is never included in the JSON response; only
its SHA-256 hash is stored. `POST /api/auth/refresh` rotates the cookie and
returns a new 15-minute access token in the login response shape. A refresh
token expires after 7 days, while its token family has a 30-day absolute
expiry. Reuse of a revoked token revokes the rest of its family.

`POST /api/auth/logout` revokes the cookie's refresh token and clears the
cookie. Refresh cookies use `HttpOnly`, `SameSite=Strict`, and the `/api/auth`
path. Their `Secure` flag defaults to off in Development and on elsewhere; set
`RefreshTokens__Cookie__Secure` to `true` or `false` to override this behavior.
Use `true` for HTTPS deployments.

## Customer bank accounts

An authenticated user with the `Customer` role can create an account with
`POST /api/accounts`. The request accepts only `accountType` (`Checking` or
`Savings`) and `currency` (`INR` or `USD`); the authenticated JWT subject
determines the owner. Successful requests return HTTP 201 with the account
details. The server generates a cryptographically random 12-digit account
number and initializes the balance to zero and status to Active.

Customers can list their accounts with `GET /api/accounts` or fetch an
individual account with `GET /api/accounts/{id}`. Both endpoints scope queries
to the authenticated JWT subject; requests for missing or another customer's
account return the same HTTP 404 response.

Admins can freeze or unfreeze an account with
`POST /api/admin/accounts/{id}/freeze` and
`POST /api/admin/accounts/{id}/unfreeze`. A changed status increments the
account version; repeated requests for the current state are idempotent.
Concurrent stale updates return HTTP 409.

Transactions enforce positive amounts and account requirements for deposits,
withdrawals, and transfers. The internal ledger posting engine accepts pending
transactions and posting lines; it atomically validates and updates customer
and internal ledger balances, records immutable ledger entries, and marks the
transaction completed. It is an application service only; customers cannot
create or modify internal ledger accounts or submit posting lines through a
public API.

Accounting uses integer smallest-currency units only. Customer bank-account
balances represent liabilities: credits increase balances and debits decrease
them. Internal ledger account balances use their normal balance: debits
increase Asset and Expense balances, while credits increase Liability, Equity,
and Income balances. Every posting must have equal total debits and credits.
Account versions, transaction status concurrency checks, and a unique posting
anchor protect against stale updates and duplicate posting; PostgreSQL
concurrency behavior still needs integration testing against PostgreSQL.

Apply the schema migration with:

```sh
dotnet ef database update --project src/CoreBanking.Api/CoreBanking.Api.csproj
```

## Authentication tests

Run the API-level login and JWT middleware tests with:

```sh
dotnet test CoreBankingSystem.slnx
```

These tests use an isolated in-memory SQLite database and do not require the
PostgreSQL container. SQLite tests exercise conditional rotation, but concurrent
requests can encounter SQLite lock contention and do not establish
PostgreSQL-specific concurrency behavior. Run the refresh concurrency test
against PostgreSQL before relying on its production locking semantics.
