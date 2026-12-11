# AST / ARIA in 0.9 Beta

AETHER remains standalone by default. AST is optional and is not an entitlement to
execute maintenance actions.

## Setup and discovery

The product switch is `-AST`; the Inno Setup spelling `/AST` is also accepted.
Both write only `ast-mode.json` with `enabled: true`. Without either switch the
marker is false. No credentials, enrollment, ARIA process, service or network
listener are created by setup.

An existing standalone installation can subsequently opt in through
**Einstellungen > AST / ARIA**. Selecting the local ARIA repository is discovery
only. Discovery is restricted to `\\wsl.localhost\<distribution>\...`; it does not
grant trust. Previously explicitly paired user state is retained across updates;
omitting the setup switch does not revoke a user's earlier authenticated adoption.

## Existing security boundaries

- ARIA uses its existing personal login, credential revision, active account,
  group administrator role and unblocked administrator module. No alternative
  users, login tokens, identity provider, certificate authority or public API
  authentication scheme are introduced.
- Pairing keys use ARIA's existing encrypted grant vault, ownership/mode checks,
  atomic writes and Fernet master key. `ARIA_SOCIAL_SECRET_DIR` remains the
  existing storage override; Google configuration or Google authorization is
  not required for this use of the shared vault.
- AETHER uses its compiled component-manifest trust anchor, program-file
  manifest and executable/DLL hashes, the current Windows user SID, private
  Windows directory ACLs and CurrentUser DPAPI.
- ARIA retains its reviewed Windows installation path and executable SHA-256
  from `config/integrations/windows-services.json`. It verifies the actual
  program manifest, component binding and executable/DLL contents. Updating the
  product does not silently bypass an obsolete ARIA installation pin.
- Pairing and reads use the existing ARIA access audit and AETHER action journal.
  Keys, private keys, session cookies and comparison codes are not audit payloads.

## Local transport and dual consent

There is **no peer TCP listener**, shell, PowerShell, process launcher or remote
file/registry API in this connector. Its fixed message files live in the current
Windows user's `LocalAppData\AetherCockpit\AstIntegration\<installation-id>` directory.
The installation ID namespaces the normalized application root; Portable,
development and installed copies do not inherit one another's stored authority.
The protected state independently rechecks the exact application root, process
path, mailbox and Windows SID before use. ARIA accepts
only that Windows profile path on a local WSL DrvFS/9p mount. The selected WSL
distribution and actual ARIA source root must match the offer. This is a local
Windows/WSL contract, not remote pairing.

1. The Windows user explicitly creates a 180-second, one-time offer. It binds
   product/component IDs, Windows SID, both local roots, installation proof,
   pair ID, nonce and an ephemeral P-256 public key.
2. A currently authenticated, authorized ARIA administrator requests pairing on
   `/aether-integration`. ARIA verifies the offer and pinned installation, stores
   the pending grant encrypted and writes its ephemeral public-key proposal.
3. ECDH/HKDF-SHA256 derives a pair-specific key bound to the exact offer and
   proposal bytes. Both screens display the same 48-bit comparison code.
   The code must be compared on the genuine, authenticated ARIA page and AETHER,
   not merely copied from an untrusted request.
4. The Windows user explicitly confirms the match. AETHER writes an authenticated
   confirmation. This alone enables no reads.
5. The still-authorized ARIA administrator explicitly confirms. Current account,
   revision and module rights are rechecked transactionally. Only then is the
   grant activated and an authenticated activation receipt issued.

The key is a scoped local pairing credential, not an ARIA login token.
Private/pairing key material is persisted only inside DPAPI or the existing ARIA
encrypted vault. OS administrators and the respective operating-system account
owners remain trusted; this does not protect a compromised Windows or WSL owner.

## Versioned, read-only contract

Schema and protocol are both version 1. Authenticated message bodies bind sender
and recipient product/component IDs, pair ID, request ID, correlation ID, nonce,
issued-at time, exact action and object payload. HMAC-SHA256 authenticates the
exact serialized bytes with a domain separator. Unknown fields, duplicate fields,
unsupported versions, wrong identities, reflected messages and invalid MACs fail
closed. Messages are bounded to 32 KiB and twelve JSON levels.

Only parameterless requests for these five capabilities are accepted:

| Capability | Actual source |
|---|---|
| `health.read` | Last Cockpit health status |
| `system.read` | Cockpit system/performance status |
| `guardian.read` | Existing Guardian status summary |
| `intelligence.read` | Semantic availability/status and local model controls |
| `capabilities.read` | Product version and the fixed local/read-only capability list |

These are current status summaries, not complete diagnostic exports, a new model
provider or a claim that an unavailable model is ready. No maintenance or mutation
capability is negotiated.

Ordinary messages expire after 120 seconds, with at most five seconds of future
clock skew. AETHER durably consumes request IDs/nonces in its DPAPI state before
dispatch. ARIA consumes authenticated response IDs/nonces transactionally.
Unexpired replay state is never discarded to make room; capacity exhaustion
rejects further requests. A private per-pair exchange lock serializes ARIA reads.
Response action, request and correlation must match the outstanding request.

## Status and revocation

UI labels distinguish standalone, AST enabled/unpaired, ARIA discovered,
pending pairing, authenticated pairing, integrated, degraded and revoked.
Discovery and a saved credential alone are not reported as a successful read.

Either the Windows user or a currently authorized ARIA administrator can revoke.
Windows clears local private/pairing key authority durably. ARIA disables the
grant before attempting receipt delivery, even if the peer or vault is currently
unavailable. Further reads fail closed. Authenticated revocation receipts remain
effective after an offline interval; this does not relax ordinary message expiry.
Changing an ARIA credential revision does not transfer the old pairing to the new
session. An authorized administrator can still revoke an old grant.

An unavailable peer, changed product pin, corrupt state or unavailable audit/store
is a visible error, never a successful integration. Re-pairing requires a new
offer and both confirmations. Uninstall is unnecessary.

## Qualification

Focused Windows tests cover standalone inactivity, discovery without trust, both
consent gates, all five capabilities, identity/direction/version/shape checks,
durable replay rejection and both revocation directions. ARIA tests use the real
login perimeter, roles, credential revisions, encrypted vault and audit.
The opt-in Windows/WSL cross-runtime fixture exercises the actual connector
implementations together with isolated product/account data and programmatic
consent. It is not a real installed-product adoption or an operator consent record.

Remote pairing, cloud/domain discovery, privileged maintenance and free-form
agent actions are post-Beta scope.
