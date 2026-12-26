# PIM.Setup — Configuration Manager Specification

## 0. Purpose

PIM.Setup is a standalone Terminal.Gui v2 TUI that manages KralnPIM configuration. It replaces manual YAML editing and handles the complete first-run experience: creating `config.yaml`, running OAuth flows, storing passwords, testing connections, and initializing the SQLite database. It also supports editing existing configurations.

This spec also introduces CalDAV as a first-class account type, independent from IMAP. CalDAV accounts have their own username, password, and calendar list — they are not nested under IMAP accounts. This requires changes to PIM.Core's config model, validation, and PIM.Server's provider registry (see Section 14).

Run via:
```sh
dotnet run --project src/PIM.Setup [-- --config-path /path/to/config.yaml]
```

Default config path: `~/.pim/config.yaml`

---

## 1. Project Structure

```
src/PIM.Setup/
    PIM.Setup.csproj
    Program.cs                  # Entry point, CLI args, Application lifecycle
    SetupApp.cs                 # Window subclass, main menu, view swapping
    Config/
        ConfigSerializer.cs     # YAML round-trip (load via PIM.Core, serialize via YamlDotNet)
    Auth/
        GoogleAuthFlow.cs       # Loopback HTTP listener OAuth flow
        GraphAuthFlow.cs        # MSAL device code flow
    Views/
        MainMenuView.cs         # Top-level navigation
        AccountListView.cs      # List accounts with status, add/edit/remove/test
        AccountWizardView.cs    # Multi-step account creation and editing
        SettingsView.cs         # UI, System, Storage, Server settings forms
        ConnectionTestView.cs   # Progress display and results for connection tests
tests/PIM.Setup.Tests/
    PIM.Setup.Tests.csproj
    Config/
        ConfigSerializerTests.cs
```

### Dependencies

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <InternalsVisibleTo Include="PIM.Setup.Tests" />
  </ItemGroup>
  <ItemGroup>
    <PackageReference Include="Terminal.Gui" Version="2.0.0-develop.5043" />
    <PackageReference Include="YamlDotNet" Version="18.1.2" />
    <PackageReference Include="MailKit" Version="4.18.2" />
    <PackageReference Include="Google.Apis.Auth" Version="1.69.0" />
    <PackageReference Include="Microsoft.Identity.Client" Version="4.82.1" />
    <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="10.0.3" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\PIM.Core\PIM.Core.csproj" />
  </ItemGroup>
</Project>
```

PIM.Setup does **not** reference `PIM.Sync.*` projects. The OAuth flow code (~50 lines for Google, ~30 lines for O365) is duplicated to avoid pulling in the full sync provider dependency trees (Google.Apis.Gmail, Microsoft.Graph, Ical.Net, etc.). The setup tool never syncs — it only authenticates and tests connectivity.

### Solution File

Add to `PIM.slnx`:
```xml
<Project Path="src/PIM.Setup/PIM.Setup.csproj" />
<Project Path="tests/PIM.Setup.Tests/PIM.Setup.Tests.csproj" />
```

---

## 2. Entry Point

`Program.cs` follows the same pattern as `PIM.Tui/Program.cs`:

```csharp
// Parse --config-path arg (default: ~/.pim/config.yaml)
// Create ILoggerFactory
// using IApplication guiApp = Application.Create();
// guiApp.Init();
// using var app = new SetupApp(configPath, loggerFactory);
// guiApp.Run(app);
```

On startup, `SetupApp` calls `ConfigSerializer.LoadOrDefault(configPath)`:
- If `config.yaml` exists: load it, populate in-memory `PimConfig` for editing
- If it doesn't: start with defaults (empty accounts, default storage/server settings)

---

## 3. UI Layout

### 3.1 SetupApp (Window)

`SetupApp` extends `Window` with a swappable content area and a status bar. Views are swapped by removing the current view and adding the new one — no `TabView` (setup is menu-driven, not tabbed).

```
+---------------------------------------------------------------------+
| KralnPIM Setup                                                      |
|                                                                     |
|  [content area — one view at a time]                                |
|                                                                     |
| Status: Ready                                                       |
+---------------------------------------------------------------------+
```

The status bar uses the same `Label` at `Pos.AnchorEnd(1)` with auto-clear pattern from `TuiApp`.

### 3.2 MainMenuView

```
  Config: ~/.pim/config.yaml         [exists]
  Database: ~/.pim/pim.db            [not found]
  Accounts: 2 configured

  1. Accounts          Add, edit, remove, and test accounts
  2. UI Settings       Timezones
  3. System Settings   Weather location and provider
  4. Storage Settings  Database path, attachments, buffer window
  5. Server Settings   Listen address and ports
  ─────────────────────────────────────
  6. Test All          Run connection tests for all accounts
  7. Save & Exit       Write config and exit
  8. Exit              Exit without saving
```

`ListView` with 8 items. Navigate with arrow keys + `Enter`, or press the number key directly. `Esc` from any sub-view returns here.

Status line at top shows:
- Config file path and whether it exists
- DB path and whether it exists
- Number of configured accounts

"Save & Exit" validates the config (same rules as `ConfigLoader.Validate`), writes YAML, ensures DB is initialized, then exits. If validation fails, show errors and stay.

"Exit" without saving uses a two-press confirmation if there are unsaved changes: first press shows a status bar warning, second press exits.

### 3.3 AccountListView

```
  Accounts                                            [A]dd   [Esc] Back

  Type       Display Name         Auth Status       Actions
  ─────────────────────────────────────────────────────────────────────
  IMAP       Personal             Has password      [E]dit [T]est [D]el
  Google     Work (Google)        Has token          [E]dit [T]est [D]el
  O365       Work (O365)          No token           [E]dit [T]est [D]el
  CalDAV     Radicale             Has password       [E]dit [T]est [D]el
```

`ListView` of configured accounts. Auth status column queries the DB:
- IMAP: `IAuthRepository.GetImapPasswordAsync` → "Has password" / "No password"
- CalDAV: `IAuthRepository.GetCalDavPasswordAsync` → "Has password" / "No password"
- Google: `IAuthRepository.GetOAuthTokenAsync` → "Has token" / "No token"
- O365: `IAuthRepository.GetOAuthTokenAsync` → "Has token" / "No token"

Key bindings:
- `A` — Add new account (opens AccountWizardView)
- `E` — Edit selected account (opens AccountWizardView pre-filled)
- `T` — Test selected account (opens ConnectionTestView)
- `D` — Delete selected account (two-press confirmation: first press shows status bar warning, second press deletes)
- `Esc` — Return to main menu

On deletion, removes account from in-memory config and deletes stored credentials from `oauth_tokens` and `imap_credentials` tables (best-effort). Does NOT delete synced email/calendar data (separate concern).

---

## 4. Account Wizard

Multi-step form within `AccountWizardView`. Each step validates before allowing "Next". "Back" returns to the previous step. "Cancel" returns to account list without changes.

### 4.1 Step 1: Account Type

```
  Add Account                                         Step 1 of N

  Choose account type:

    ( ) IMAP / SMTP        Standard email server
    (o) Google              Gmail + Google Calendar via OAuth
    ( ) Office 365          O365 Mail + Calendar via device code auth
    ( ) CalDAV              Standalone calendar server (Radicale, Nextcloud, etc.)

                                             [Next]   [Cancel]
```

`ListView` with 4 options (RadioGroup does not exist in Terminal.Gui v2). `NoTypeAheadMatcher` disables letter-key search so number keys work. Enter on a selected item (via `ListView.Accepting`) or pressing `1`–`4` (via `KeyDown` with `new Key('1')` etc.) selects the type and immediately advances to the next step. A hint label reads "Press 1-4 or Enter to select".

Selection determines subsequent steps:
- IMAP: 4 steps (type → fields → password → auth+test)
- Google: 4 steps (type → fields → auth+test → calendar selection)
- O365: 4 steps (type → fields → auth+test → calendar selection)
- CalDAV: 4 steps (type → fields → password → calendar selection)

EventKit accounts are configured in YAML only; the wizard does not offer EventKit.

When editing an existing account, account type is read-only (displayed but not changeable).

### 4.2 Step 2: Account Details

Fields vary by account type. All use `TextField` with validation on "Next".

**IMAP:**
```
  IMAP Account Details                                Step 2 of 4

  Account ID:     [personal-imap_________]    unique slug, a-z 0-9 hyphens
  Display Name:   [Personal________________]
  Sender Name:    [John Doe________________]
  IMAP Host:      [mail.example.com________]
  IMAP Port:      [993____]
  Use TLS:        [X]
  SMTP Host:      [mail.example.com________]
  SMTP Port:      [587____]
  Username:       [user@example.com________]
  Ignore SSL Errors: [ ]

                                    [Back]   [Next]   [Cancel]
```

Validation:
- Account ID: required, `^[a-z0-9-]+$`, unique among all accounts
- Display Name: required
- Sender Name: optional
- IMAP Host: required
- IMAP Port: required, integer 1–65535
- SMTP Host: required
- SMTP Port: required, integer 1–65535
- Username: required
- Ignore SSL Errors: optional

**Google:**
```
  Google Account Details                              Step 2 of 4

  Account ID:      [work-google____________]
  Display Name:    [Work (Google)___________]
  Sender Name:     [John Doe________________]

  Uses built-in Google OAuth credentials — no API registration needed.

                                    [Back]   [Next]   [Cancel]
```

Validation:
- Account ID: required, `^[a-z0-9-]+$`, unique
- Display Name: required
- Sender Name: optional
- `client_id`/`client_secret` are optional YAML overrides; built-in defaults are used when absent

**Office 365:**
```
  Office 365 Account Details                          Step 2 of 4

  Account ID:      [work-o365______________]
  Display Name:    [Work (O365)_____________]
  Sender Name:     [John Doe________________]

  Uses built-in O365 OAuth credentials — no API registration needed.

                                    [Back]   [Next]   [Cancel]
```

Validation:
- Account ID: required, `^[a-z0-9-]+$`, unique
- Display Name: required
- Sender Name: optional
- `tenant_id`/`client_id` are optional YAML overrides; built-in defaults are used when absent

### 4.3 Step 3 (IMAP and CalDAV): Password

```
  Password                                            Step 3 of 4

  Password for user@example.com:
  [**************************]

  Confirm password:
  [**************************]

  Password is stored in the local database, not in config.yaml.

                                    [Back]   [Next]   [Cancel]
```

`TextField` with `Secret = true`. Passwords must match. Held in memory until the final step persists to DB. Used by both IMAP accounts (for IMAP/SMTP auth) and CalDAV accounts (for Basic Auth).

### 4.4 Step 2 (CalDAV only): Account Details

```
  CalDAV Account Details                              Step 2 of 4

  Account ID:     [my-radicale___________]    unique slug, a-z 0-9 hyphens
  Display Name:   [Radicale________________]
  Server URL:     [https://radicale.example.com/]
  Username:       [user@example.com________]
  Ignore SSL Errors: [ ]

                                    [Back]   [Next]   [Cancel]
```

Validation:
- Account ID: required, `^[a-z0-9-]+$`, unique among all accounts
- Display Name: required
- Server URL: required
- Username: required
- Ignore SSL Errors: optional

### 4.5 Step 4 (CalDAV only): Calendars

```
  Calendar Selection                             Step 4 of 4

  [x] Personal
  [ ] Family
  [x] Busyfree  [SINK]

  [Select All]  [Select None]  [Add Manually]

                [Back]   [Done]   [Cancel]
```

The wizard discovers calendars from the configured server URL (PROPFIND) and lists them with checkboxes. `Space` toggles selection; `F` marks the selected calendar as a free/busy sink. "Add Manually" opens an inline calendar ID/URL form. At least one calendar is required for CalDAV accounts.

Validation:
- Calendar ID: required, non-empty
- CalDAV URL: required, valid URI

"Done" saves the account and password, cleans up events from deselected calendars, and returns to the account list.

### 4.6 Final Step (IMAP): Authenticate & Test

```
  Authenticate & Test                           Step 4 of 4

  Press [Authenticate] to save credentials.

  [Authenticate]   [Next]   [Back]   [Cancel]
```

Pressing "Authenticate" initializes the database, saves the IMAP password, and reports status. Full IMAP/SMTP connection tests are available from the account list (`T`).

### 4.7 Step 3 (Google / O365): Authenticate & Test

```
  Authenticate & Test                           Step 3 of 4

  Press [Authenticate] to start OAuth.

  [Authenticate]   [Next]   [Back]   [Cancel]
```

The Authenticate button has default focus. When pressed, the database is initialized and the OAuth flow runs, with status updates appended to the output area. "Next" advances to the calendar selection step (Step 4 of 4).

For Google, the authenticate step runs the loopback OAuth flow (see Section 5.1). For O365, it runs the device code flow (see Section 5.2). "Next" saves the account config and advances to calendar selection.

**SaveAccount idempotency:** `SaveAccount()` is called at multiple wizard steps. To prevent duplicate account entries, after the first save for a new account, the wizard sets `_editing = account` so subsequent saves update the existing entry instead of appending.

Checks per account type:
- **IMAP**: Save password to DB (connection tests run from the account list)
- **Google**: Google OAuth loopback flow
- **O365**: MSAL device code flow
- **CalDAV**: Save password to DB → discover calendars (PROPFIND)

---

## 5. OAuth Integration

### 5.1 Google OAuth (GoogleAuthFlow)

Adapted from `GoogleOAuthHelper.AuthorizeAsync` in `src/PIM.Sync.Google/GoogleOAuthHelper.cs`.

**Scopes:**
```csharp
"https://www.googleapis.com/auth/gmail.modify",
"https://www.googleapis.com/auth/calendar.events",
"https://www.googleapis.com/auth/calendar.readonly"
```

**Flow:**
1. Create `GoogleAuthorizationCodeFlow` with client ID, client secret, scopes
2. Check for existing valid token via `IAuthRepository.GetOAuthTokenAsync`
3. If token exists and has a refresh token, return success (token is already stored)
4. Allocate random loopback port via `TcpListener(IPAddress.Loopback, 0)`
5. Start `HttpListener` on `http://127.0.0.1:{port}/`
6. Build authorization URL via `flow.CreateAuthorizationCodeRequest(redirectUri).Build()`
7. Invoke `onAuthUrl?.Invoke(url)` callback — caller receives the URL for explicit browser/clipboard control
8. Update TUI via `onStatus`: "Open this URL to authorize:\n{url}"
9. Wait for callback asynchronously (with cancellation support)
10. Extract `code` from query string
11. Exchange code via `flow.ExchangeCodeForTokenAsync(accountId, code, redirectUri, ct)`
12. Persist token: `IAuthRepository.SaveOAuthTokenAsync(new OAuthToken(...))`
13. Return HTML response to browser: "Authorization successful! You can close this window."

**TUI coordination:** The `HttpListener` runs on `Task.Run` to avoid blocking the Terminal.Gui event loop. Status updates via `App?.Invoke()` (instance API, not static `Application.Invoke()`). A "Cancel" button cancels the `CancellationTokenSource`, which stops the listener.

**Browser/clipboard:** `TryOpenBrowser` and `TryCopyToClipboard` are `internal static` methods on `GoogleAuthFlow`. They are NOT called automatically during `AuthorizeAsync` — instead, the auth URL is passed to the caller via the `onAuthUrl` callback. The account wizard binds `b` → `TryOpenBrowser(url)` and `c` → `TryCopyToClipboard(url)` as explicit key handlers, with guidance text: "Press [b] to open in browser, [c] to copy to clipboard". This works reliably inside the TUI (unlike auto-launch which silently fails).

### 5.2 Office 365 Device Code (GraphAuthFlow)

Adapted from `GraphAuthProvider` in `src/PIM.Sync.Graph/GraphAuthProvider.cs`.

**Scopes:**
```csharp
"Mail.ReadWrite", "Mail.Send", "Calendars.ReadWrite"
```

**Flow:**
1. Build MSAL app: `PublicClientApplicationBuilder.Create(clientId).WithAuthority($"https://login.microsoftonline.com/{tenantId}").Build()`
2. Wire token cache serialization to `IAuthRepository` (same base64 MSAL cache blob pattern as `GraphAuthProvider.EnsureMsalApp`)
3. Try silent acquisition from existing cache (via `IAuthRepository.GetOAuthTokenAsync`)
4. If no cached token: call `AcquireTokenWithDeviceCode` with callback
5. The callback receives verification URL and user code — display in TUI:

```
  To sign in, visit:  https://microsoft.com/devicelogin
  Enter this code:    ABCD-EFGH

  Waiting for authentication...           [Cancel]
```

6. MSAL handles polling. On success, the `SetAfterAccessAsync` hook persists the cache blob
7. Update TUI with success

**Token storage:** MSAL cache blob is stored as base64 in `oauth_tokens.access_token`. The `refresh_token` field is set to `"msal-managed"`. Expiry is set to `DateTimeOffset.UtcNow.AddDays(90)`.

---

## 6. Connection Testing

`ConnectionTestView` runs tests for a single account and displays results. "Test All" from the main menu runs tests for every account sequentially in the same view.

All tests use a 15-second timeout via `CancellationTokenSource.CreateLinkedTokenSource`.

### 6.1 IMAP

```csharp
using var client = new ImapClient();
if (account.IgnoreSslErrors == true)
    client.ServerCertificateValidationCallback = (_, _, _, _) => true;
await client.ConnectAsync(host, port, useTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct);
await client.AuthenticateAsync(username, password, ct);
// Report: server banner, CONDSTORE capability, mailbox count
await client.DisconnectAsync(true, ct);
```

### 6.2 SMTP

```csharp
using var client = new SmtpClient();
if (account.IgnoreSslErrors == true)
    client.ServerCertificateValidationCallback = (_, _, _, _) => true;
await client.ConnectAsync(host, port, SecureSocketOptions.StartTls, ct);
await client.AuthenticateAsync(username, password, ct);
// Report: server greeting
await client.DisconnectAsync(true, ct);
```

### 6.3 Google Token Verification

```csharp
var token = await authRepo.GetOAuthTokenAsync(accountId, ct);
// If no token: "No token — run authentication first"
// Build GoogleAuthorizationCodeFlow, load token, attempt refresh
// If refresh succeeds: "Token valid, expires at {time}"
// If refresh fails: "Token expired/revoked — re-authentication needed"
```

### 6.4 O365 Token Verification

```csharp
var stored = await authRepo.GetOAuthTokenAsync(accountId, ct);
// If no token: "No token — run authentication first"
// Build MSAL app, deserialize cache, try AcquireTokenSilent
// If succeeds: "Token valid, expires at {time}"
// If fails: "Token expired — re-authentication needed"
```

### 6.5 CalDAV

Tests each calendar URL in the CalDAV account. Uses the account's own username and password (stored via `IAuthRepository.GetCalDavPasswordAsync`).

```csharp
var password = await authRepo.GetCalDavPasswordAsync(accountId, ct);
SocketsHttpHandler handler = new();
if (account.IgnoreSslErrors == true)
    handler.SslOptions = new SslClientAuthenticationOptions
    {
        RemoteCertificateValidationCallback = (_, _, _, _) => true,
    };
using var client = new HttpClient(handler);
var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);

// Test each calendar URL
foreach (var cal in account.Calendars)
{
    var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), cal.Url);
    request.Headers.Add("Depth", "0");
    request.Content = new StringContent(
        "<?xml version=\"1.0\"?><propfind xmlns=\"DAV:\"><prop><getctag xmlns=\"http://calendarserver.org/ns/\"/></prop></propfind>",
        Encoding.UTF8, "application/xml");

    var response = await client.SendAsync(request, ct);
    // 207 Multi-Status: "{cal.Id}: Connected, ctag={value}"
    // 401: "{cal.Id}: Authentication failed"
    // Other: "{cal.Id}: HTTP {statusCode}: {reasonPhrase}"
}
```

---

## 7. Config Serialization

### 7.1 Loading

Delegate to `ConfigLoader.Load(path)` from PIM.Core for deserialization. If the file doesn't exist, return a default config:

```csharp
public static PimConfig CreateDefault() => new(
    Accounts: [],
    Ui: new UiConfig("UTC", null),
    System: new SystemConfig(null, "open-meteo"),
    Storage: new StorageConfig("~/.pim/pim.db", "~/Downloads/pim-attachments", 6, 6),
    Server: new ServerConfig("127.0.0.1", 9400, 9401)
);
```

### 7.2 Serialization

PIM.Setup defines its own public DTO classes that mirror the private DTOs in `ConfigLoader.cs`. This avoids modifying PIM.Core for a setup-only concern.

```csharp
public static void Save(PimConfig config, string path)
{
    var dto = MapToDto(config);
    var serializer = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    var dir = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(dir))
        Directory.CreateDirectory(dir);

    File.WriteAllText(path, serializer.Serialize(dto));
}
```

DTO property ordering must match `config.example.yaml`: accounts → ui → system → storage → server.

`AccountType` and `CalendarType` enums serialize as lowercase strings (`"imap"`, `"google"`, `"office365"`, `"caldav"`, `"eventkit"`). Use a `IYamlTypeConverter` or serialize via the DTO using string fields.

**Known limitation:** YAML comments are not preserved on round-trip. Editing an existing config that had comments will lose them.

### 7.3 Validation

Before saving, validate the in-memory config using the updated rules (extending `ConfigLoader.Validate`):

- At least one account
- Account IDs non-empty and unique
- Display name required per account
- IMAP: host, port (1–65535), smtp host, smtp port (1–65535), username all required
- Google: client_id/client_secret optional (built-in defaults)
- O365: tenant_id/client_id optional (built-in defaults)
- CalDAV: username required, at least one calendar with non-empty id and url
- EventKit: calendars cannot be marked `freebusy_sink`
- Storage db_path non-empty
- Server ports 1–65535

Display all validation errors in the status bar. Do not write the file until validation passes.

---

## 8. Database Initialization

Reuse `DbConnectionFactory` and `MigrationRunner` from PIM.Core.

```csharp
// 1. Resolve ~ in db_path
var dbPath = config.Storage.DbPath.Replace("~", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

// 2. Ensure directory exists
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

// 3. Create factory and run migrations
var factory = new DbConnectionFactory(dbPath);
var runner = new MigrationRunner(factory, logger);
await runner.RunAsync(FindSqlDirectory(), ct);
```

`FindSqlDirectory()` walks up from `AppContext.BaseDirectory` looking for the `sql/` directory (same pattern as `PIM.Server/Program.cs` lines 107–118).

DB initialization runs:
- During the account wizard's final auth+test step (before any credential storage)
- Automatically before any operation that touches `IAuthRepository`
- On "Save & Exit" if the DB doesn't exist yet

---

## 9. Settings Forms

Each settings section is a single-screen form with `TextField` inputs and a `[Save]` / `[Cancel]` footer. "Save" writes to the in-memory config and returns to the main menu. "Cancel" discards changes and returns.

### 9.1 UI Settings

| Field | Widget | Default | Validation |
|---|---|---|---|
| Primary Timezone | TextField | `"UTC"` | Must be valid `TimeZoneInfo.FindSystemTimeZoneById` |
| Secondary Timezone | TextField | (empty) | If non-empty, must be valid timezone ID |

### 9.2 System Settings

| Field | Widget | Default | Validation |
|---|---|---|---|
| Weather Location | TextField | (empty) | If non-empty, must match `lat,lon` with valid numeric ranges |
| Weather Provider | Label (read-only) | `"open-meteo"` | Only supported provider |

### 9.3 Storage Settings

| Field | Widget | Default | Validation |
|---|---|---|---|
| Database Path | TextField | `~/.pim/pim.db` | Non-empty |
| Attachment Download Dir | TextField | `~/Downloads/pim-attachments` | Non-empty |
| Buffer Months Back | TextField | `6` | Positive integer |
| Buffer Months Forward | TextField | `6` | Positive integer |

If DB path changes, show warning: "Changing the database path will not migrate existing data."

### 9.4 Server Settings

| Field | Widget | Default | Validation |
|---|---|---|---|
| Listen Address | TextField | `127.0.0.1` | Valid IP address |
| REST Port | TextField | `9400` | Integer 1–65535 |
| WebSocket Port | TextField | `9401` | Integer 1–65535, must differ from REST port |

---

## 10. Edge Cases

### Editing accounts with existing tokens
When editing a Google account's `client_id`/`client_secret` or an O365 account's `tenant_id`/`client_id` in `config.yaml`, changing these credentials invalidates existing tokens; re-authenticate after saving.

### Re-authentication
Connection test detects expired/revoked tokens and offers: "Token expired. Re-authenticate now? [Yes] [No]". "Yes" runs the OAuth flow. The new token overwrites the old via `INSERT OR REPLACE` in `oauth_tokens`.

### Removing the last account
Warn: "At least one account is required. The config will not pass validation until you add an account." Allow removal but block "Save & Exit" until at least one account exists.

### No existing config (first run)
Start with `CreateDefault()`. Main menu shows "Config: ~/.pim/config.yaml [new]". Guide user to add at least one account before saving.

### Config parse errors
If `ConfigLoader.Load` throws `ConfigValidationException`, display errors and offer: "Start fresh with defaults? [Yes] [No]". "No" exits the application (user must fix YAML manually).

### Server currently running
On startup, attempt `HTTP GET http://{listenAddress}:{restPort}/api/system/clock` (lightweight endpoint). If it responds, show in status: "PIM Server is running. Restart it after saving for changes to take effect."

---

## 11. Error Handling

All errors are caught, displayed in the status bar, and never crash the application. Pattern matches `TuiApp.ShowError` (src/PIM.Tui/TuiApp.cs line 96).

### Validation errors
Displayed in the status bar when "Next" or "Save" is pressed. The form stays on the current step until errors are resolved.

### OAuth failures
| Scenario | Message |
|---|---|
| Timeout waiting for Google callback | "Authorization timed out. Try again." |
| User denied Google access | "Authorization denied by user." |
| O365 device code expired | "Device code expired. Try again." |
| Network error during token exchange | "{exception message}" with "Retry" option |

### Connection test failures
| Scenario | Message |
|---|---|
| DNS resolution failure | "Could not resolve hostname '{host}'" |
| Connection refused | "Connection refused to {host}:{port}" |
| TLS handshake failure | "TLS handshake failed: {detail}" |
| Authentication failure | "Authentication failed: invalid username or password" |
| Timeout (15s) | "Connection timed out after 15 seconds" |
| CalDAV 401 | "CalDAV authentication failed (HTTP 401)" |
| CalDAV 404 | "Calendar URL not found (HTTP 404)" |

### File system errors
| Scenario | Message |
|---|---|
| Permission denied writing config | "Cannot write to {path}: permission denied" |
| Cannot create ~/.pim directory | "Cannot create directory {path}: {reason}" |

---

## 12. Testing Strategy

### Unit tests (PIM.Setup.Tests)

- **ConfigSerializer round-trip**: serialize → deserialize → compare for all account types, optional fields, empty calendars
- **ConfigSerializer defaults**: `CreateDefault()` produces valid structure
- **ConfigSerializer null handling**: `OmitNull` omits optional fields, doesn't omit required fields
- **DTO mapping**: all `PimConfig` fields survive the config → DTO → YAML → DTO → config round-trip
- **Account ID validation**: regex accepts `a-z0-9-`, rejects spaces/uppercase/special chars
- **Port validation**: accepts 1–65535, rejects 0, negative, >65535, non-numeric
- **Timezone validation**: accepts "America/New_York", rejects "Not/A/Timezone"

### Manual testing

- OAuth flows (require real credentials, cannot be automated in CI)
- Terminal.Gui view layout and navigation
- Full end-to-end: fresh setup → add Google account → OAuth → test → save → run server

---

## 13. Acceptance Criteria

- [ ] `dotnet build PIM.slnx` compiles PIM.Setup with zero errors and zero warnings (except known Terminal.Gui CS0618)
- [ ] `dotnet test PIM.slnx` passes all PIM.Setup.Tests
- [ ] First-run: creates `~/.pim/config.yaml` and `~/.pim/pim.db` from scratch
- [ ] Existing config loads, edits round-trip, saves without data loss (except YAML comments)
- [ ] IMAP wizard: collects all fields, stores password in DB (connection tests available from the account list)
- [ ] Google wizard: uses built-in credentials, completes loopback OAuth, token in DB, selects calendars
- [ ] O365 wizard: uses built-in credentials, completes device code flow, token in DB, selects calendars
- [ ] CalDAV wizard: collects server URL, username, password, discovers calendars (PROPFIND), selects calendars
- [ ] All settings forms (UI, System, Storage, Server) load, edit, save correctly
- [ ] Account removal cleans up DB credentials
- [ ] Connection tests show clear pass/fail with specific error messages
- [ ] Config validation matches `ConfigLoader.Validate` rules exactly
- [ ] DB migrations run correctly on fresh database
- [ ] Unsaved changes prompt on exit
- [ ] All errors caught and displayed, never crash
- [ ] PIM.Core config model updated: CalDAV is a first-class account type
- [ ] PIM.Server ProviderRegistry handles CalDAV accounts independently

---

## 14. Prerequisite Changes (PIM.Core and PIM.Server)

CalDAV becoming a first-class account type requires changes outside PIM.Setup. These must be implemented before or alongside PIM.Setup.

### 14.1 PIM.Core Config Model

**`PimConfig.cs`:**

Add `CalDav` to the `AccountType` enum (current enum also includes `EventKit`):
```csharp
public enum AccountType { Imap, Google, Office365, CalDav, EventKit }
```

CalDAV accounts use the existing `AccountConfig` record. The relevant fields are:
- `Id`, `Type` (`CalDav`), `DisplayName` — common fields
- `Username` — reuses the existing nullable field (currently IMAP-only)
- `Calendars` — list of `CalendarSourceConfig` with `Type = CalDav` and `Url` set

Additionally, `AccountConfig` has an optional `IgnoreSslErrors` (`bool?`) field. When `true`, IMAP/SMTP connections use `ServerCertificateValidationCallback = (_, _, _, _) => true` and CalDAV/HTTP connections use `SocketsHttpHandler` with the same callback. Exposed as a checkbox in the account wizard for IMAP and CalDAV account types.

**`ConfigLoader.cs`:**

Add parsing for `"caldav"` in `ParseAccountType`:
```csharp
"caldav" => AccountType.CalDav,
```

Add validation case in `Validate`:
```csharp
case AccountType.CalDav:
    if (string.IsNullOrWhiteSpace(account.Username))
        errors.Add($"Account '{account.Id}': 'username' is required for CalDAV accounts.");
    if (account.Calendars is null || account.Calendars.Count == 0)
        errors.Add($"Account '{account.Id}': at least one calendar is required for CalDAV accounts.");
    break;
```

### 14.2 IAuthRepository

Add CalDAV password storage (separate from IMAP passwords, since they're independent accounts):

```csharp
Task SaveCalDavPasswordAsync(string accountId, string password, CancellationToken ct = default);
Task<string?> GetCalDavPasswordAsync(string accountId, CancellationToken ct = default);
```

Implementation in `SqliteAuthRepository` uses a new `caldav_credentials` table, or reuses `imap_credentials` with a type discriminator. The simplest approach: rename `imap_credentials` to `credentials` with an `account_id` primary key (it already works for any account type), and add a migration. Alternatively, just reuse `imap_credentials` as-is — the table name is an implementation detail, and the column is just `account_id` + `password`.

**Recommended approach:** Reuse `imap_credentials` table as-is. Both IMAP and CalDAV store `(account_id, password)`. Add `SaveCalDavPasswordAsync` / `GetCalDavPasswordAsync` as aliases to the same table operations. The account ID uniqueness (IMAP vs CalDAV accounts have different IDs) prevents collisions.

### 14.3 SQL Migration

If renaming the table (optional, for clarity):
```sql
-- sql/003_rename_credentials.sql
ALTER TABLE imap_credentials RENAME TO credentials;
```

If reusing `imap_credentials` as-is, no migration is needed.

### 14.4 PIM.Server ProviderRegistry

Add a `BuildCalDavProvidersAsync` method alongside the existing `BuildImapProvidersAsync`, `BuildGoogleProvidersAsync`, `BuildGraphProvidersAsync`:

```csharp
private async Task BuildCalDavProvidersAsync(
    AccountConfig account,
    IAuthRepository authRepo,
    ISyncStateRepository syncStateRepo,
    ILoggerFactory loggerFactory,
    IHttpClientFactory httpClientFactory,
    CancellationToken ct)
{
    var password = await authRepo.GetCalDavPasswordAsync(account.Id, ct);
    if (password is null)
    {
        _logger.LogWarning("No password for CalDAV account {AccountId}, skipping", account.Id);
        return;
    }

    var calendars = new List<ICalendarProvider>();
    foreach (var calConfig in account.Calendars ?? [])
    {
        var httpClient = httpClientFactory.CreateClient($"caldav-{calConfig.Id}");
        calendars.Add(new CalDavCalendarProvider(
            account.Id, calConfig.Id, calConfig.Url!,
            account.Username!, authRepo, syncStateRepo,
            httpClient, loggerFactory.CreateLogger<CalDavCalendarProvider>()));
    }

    if (calendars.Count > 0)
        _calendarProviders[account.Id] = calendars;

    // CalDAV accounts have no mail provider — _mailProviders is not populated
}
```

Wire it into the account type switch in `BuildProvidersForAccountAsync`:
```csharp
AccountType.CalDav => BuildCalDavProvidersAsync(account, ...),
```

### 14.5 CalDavCalendarProvider

Update `CalDavCalendarProvider` to accept credentials from either source. Currently it calls `_authRepo.GetImapPasswordAsync(AccountId, ct)`. Change to `_authRepo.GetCalDavPasswordAsync(AccountId, ct)` when the parent account is CalDAV type, or keep a constructor parameter for the password source.

**Simplest approach:** If `imap_credentials` is reused as-is, `GetImapPasswordAsync` and `GetCalDavPasswordAsync` are the same operation. No change to `CalDavCalendarProvider` is needed — it already works.

### 14.6 config.example.yaml

Add a CalDAV account example:

```yaml
  - id: "my-radicale"
    type: caldav
    display_name: "Radicale"
    username: "user@example.com"
    # password stored in DB after setup
    calendars:
      - id: "personal"
        type: caldav
        url: "https://radicale.example.com/user/personal.ics"
      - id: "family"
        type: caldav
        url: "https://radicale.example.com/user/family.ics"
```

Remove the CalDAV calendar from the IMAP account example (it's now a separate account).

### 14.7 Existing Tests

Update tests that reference `AccountType` enum or config validation to include the new `CalDav` type. Add test cases for CalDAV account validation in `ConfigLoaderTests`.
