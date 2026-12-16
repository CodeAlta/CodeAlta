# Identity

Who is who in a fleet, and how people and machines prove it. What each may do is in
[access control](access-control.md); the keys, the device list and the policies behind both are in
[security and privacy](security-and-privacy.md).

## Principles

- **No account to stay local.** Identity appears when a person pairs a machine or links a space to a server, never
  before.
- **Devices are their keys.** Each device makes a key pair it never exports (ECDSA P-256, in the TPM, the Secure
  Enclave or the OS key store where it can), and proves possession of it on every request.
- **The server is its own small identity provider.** Microsoft, Google, GitHub or the company's SSO are ways to
  sign in, linked to an account; never the account's key, and never required at home.
- **Proof here, permission elsewhere.** This page says who is who; [access control](access-control.md) says what each
  may do, and a node's own policy has the last word on what runs on it.

## Identities

| Identity | What it is | Proved by |
| --- | --- | --- |
| Person | A human of an organization | Their devices; a passkey; a linked sign-in (Microsoft, Google, GitHub, company SSO) |
| Device | A CodeAlta Desktop, TUI or Node instance, or the browser of a phone | Its device key, in the person's device list, signed in by another device of theirs (or by an admin device for team machines) |
| Node | The role of a device that runs sessions | Its device key; bound to an owner (a person) or a team |
| Organization | The tenant of a server: a household or a company | |
| Team | People of an organization who share projects and machines | |
| Session | An agent acting for its person | Its node; across machines, a delegated token naming the person, the session and the node |
| Service identity | A team's or the organization's identity for unattended work (team automations, node pools) | Grants and account credentials (API keys, gateway keys), never a password or a subscription |
| Integration | A tool outside CodeAlta (a CI job, a script) | A scoped, expiring service token |

## Without a server

### The local person

CodeAlta gains a small profile of the person at the computer: a display name, emails (taken from the Git
configuration), an avatar. It needs no sign-in. Prompts record the person who sent them (prompt provenance gains a
person id), so a session that is later co-driven, moved or handed off keeps who wrote what.

### Paired machines

Pairing makes two devices trust each other's keys, with no account:

- **QR code**: `altanode pair`, or a desktop's **Pair a machine…**, shows a code holding the key fingerprint, the
  addresses and a one-time secret; the other device scans it.
- **Typed code**: a short one-time code (a few minutes, a few attempts) run through a password-authenticated key
  exchange (CPace or SPAKE2), so a code seen over a shoulder or through a relay gives an attacker one online guess;
  both screens then show the same short words to compare.
- **Over SSH**: **Add a machine…** in the desktop installs or finds the node through the person's own SSH access and
  reads the pairing payload over that authenticated channel: nothing to scan or type.

Each side records the other's key with what it may do (view, drive, start sessions, move sessions here, give it automations), shows
**Paired machines** with **Revoke**, and announces a new pairing on its other paired devices.

## With a server

### Setting up the owner

1. The desktop installs CodeAlta Server (this computer, another one over SSH, or a cloud VM) or is given the address
   of one that runs.
2. At its first start the server makes a one-time setup code and accepts setup only on loopback or the tailnet,
   for a limited time: "first request wins" never applies to an exposed port.
3. The desktop claims it with the code: the person becomes **Owner** of a new organization, the desktop's device key
   is the first device of the device list, and the desktop makes the person's keys and shows the **recovery key**
   once, to save or print ([security](security-and-privacy.md#keys)).
4. A passkey for the server's web pages is optional (it needs an HTTPS name; WebAuthn inside the desktop's web views
   is to be checked first).

### A new device

Three ways to sign a device in, one result: the device key in the person's device list, the keys it needs wrapped
to it.

| Way | Flow |
| --- | --- |
| From another device | The new device shows a code or QR with its key fingerprint; an existing device compares the short words, signs it into the list and wraps the keys to it. |
| Device code (headless) | `altanode join https://<server>` shows a code; the person approves it in the desktop (which signs the node in) or on the server's web page. |
| Linked sign-in or passkey | Proves the person on a new device, which then enrolls as a pending controller device of theirs with a single-use grant of a few minutes; another device of the person approves it, or their recovery key, or the owner for a person's first device (a person company sign-in created). The device list never grows by the server alone. |
| Recovery key | When every device of the person is lost: the words of the recovery key sign the new device in and give it the person's keys, on the device; it then removes the lost ones. |

### Linked sign-in methods

- **Microsoft** (personal and work accounts through the common endpoint; the account is keyed on tenant and object
  id), **Google** (keyed on `sub`; `hd` names a Workspace domain), **GitHub** (the device flow of the CodeAlta GitHub
  App, no ID token: the server reads the numeric user id and the name through the API with the user token, once, and
  keeps neither the token nor the login, which its person can change and give away), Apple later.
- **Removing** a linked account or a passkey (`DELETE /api/v1/sign-in/logins/{id}`, the person's own, or anyone's for
  `access.manage`) makes it sign nobody in; the ids are opaque hashes, never the issuer, subject or credential id. Some
  are kept: the last way in that still signs an owner without a recovery key in under the settings (an account of
  Microsoft signs nobody in while company sign-in is required), and the last passkey of the break-glass owner then
  (`sign_in.last_way_in`, checked in the same write against the settings it was judged by); and a
  company account (`sign_in.managed_by_organization`), which would only come back as a new person at its next sign-in:
  a person leaves through deprovisioning. There is no sign-out: the server keeps no session, a device key acts.
- A self-hosted server has its own host name, so it cannot use a redirect address registered once for everyone. The
  **desktop signs in through the system browser** with public client ids that the CodeAlta project registers and
  maintains, and a loopback redirect to itself. The server makes the state, the nonce and the PKCE verifier, and
  redeems the code the desktop brings back: the client secret that Google requires even for installed applications
  stays on the server, and no token of a provider reaches the desktop. The server checks the ID token (issuer,
  audience, nonce, signature, lifetime).
- **GitHub has no redirect and no secret**: the server asks GitHub for a device code with the client id of the GitHub
  App, the desktop shows the user code and opens `github.com/login/device`, and polls the server, which asks GitHub
  at most once per interval GitHub sets (`slow_down` lengthens it); the device code never leaves the server. A
  company's own GitHub Enterprise Server app is the same, at its address (`CODEALTA_SIGNIN_GITHUB_URL`).
- No registration per server: every release carries the project's ids (`PublicSignInClients`). A server may replace
  them (`CODEALTA_SIGNIN_<PROVIDER>_CLIENT_ID`, and `_CLIENT_SECRET` for Microsoft and Google), and a method whose id is
  missing is not offered. Google's client id and desktop secret ship in the packages but not in the source: the CI build
  writes them from repository secrets (`CODEALTA_SIGNIN_GOOGLE_CLIENT_ID`, `_CLIENT_SECRET`), so that secret scanners
  of the public repository have nothing to flag, and a build without them does not offer Google. Google documents that
  this secret is not confidential for an installed application; the code stays bound to its PKCE verifier. The ids are
  shared as source with the drive plugin of the artifacts (`src/Shared/SignInClients`), which asks the same clients for
  the files the user gives it.
- **Registering the GitHub App** is one confirmation in a browser: `pwsh src/CodeAlta.Server/Identity/SignIn/register-github-app.ps1`
  posts `github-app-manifest.json` (public, no permission, no webhook) to the CodeAlta organization, converts the code
  GitHub sends back (`POST /app-manifests/{code}/conversions`) and prints the app id, slug and client id. The owner
  then turns on **Enable Device Flow** in the app's settings, which a manifest cannot set, and puts the client id in
  `PublicSignInClients.GitHubClientId`. The client secret, webhook secret and private key of the conversion are not
  needed, and not kept unless `-SaveCredentialsTo` names a file.
- A linked method signs in only once a person linked it from one of their devices; an account nobody linked signs
  nobody in. Linking is not done by the device key alone, which a thief may hold: a person who has a way in signs in
  with it again first (a single-use confirmation from the same device, as for dangerous actions below), or another
  approved controller device of theirs approves this very link (its method and the device that links, signed by its
  digest, used once), or their recovery key does on the device that links (the words make its key in the device
  list there and sign the same digest; they never leave the device, and attempts count as recoveries); and their first
  way in is linked within an hour of the device joining independently of the keys of its person (the setup code, a
  sign-in, the recovery key, the owner's approval of an invited person's first device), when its key was just proved.
  For the same reason the device key alone admits no other key that signs for the person: a controller device that
  joined with an enrollment token of the person, or a new recovery key (and the removal of the one it replaces), takes
  the same step up, a confirmation of a sign-in again from the approving device, or, for a person with no way in yet,
  that device's own first hour; a device such a token brought opens no hour of its own. A passkey the server's page registers is only verified there: the signed
  completion of the device adds it, in the same write that checks the device is still an approved controller of its
  acting person, and a revocation ends what the device had in progress.
- Sign-in on the server's own web pages (a browser, the phone) needs an application the admin registers with the
  provider, or a passkey.

### Company SSO

- An organization configures its OpenID Connect provider (Entra ID, Okta, Google Workspace, Keycloak...); SAML is not
  planned.
- The owner sets its address, client id and secret; the server reads its discovery document before keeping them, and
  never gives the secret back. Changing issuer requires a new secret or an explicit choice of a public client.
  The server connects directly, without cookies, proxies or redirects, and checks the issuer and endpoints again
  when signing in. The address is the issuer or the discovery URL as the provider shows it
  (`/.well-known/openid-configuration` at its end is removed). While the owner types it, the desktop has the server read
  it without saving (`POST /api/v1/sign-in/settings/probe`, owner only, rate limited): the issuer it would keep and
  the kind of provider, so a wrong address shows before saving. Entra ID's multi-tenant `organizations` and `common`
  endpoints name their issuer with a placeholder for each tenant: accepted for Microsoft's own sign-in only, as when a token is checked, and with
  the tenants named below. For Entra ID with one tenant (`login.microsoftonline.com/<tenant>/v2.0`, by its id or a
  domain name), the server keeps the issuer the discovery document names, always the tenant's GUID, and lets in that
  tenant. The redirect registered at the provider is the loopback of the desktop under the name
  `localhost` (`http://localhost/callback`, any port; the desktop listens on IPv4 and IPv6), since Entra ID's Web platform
  registers only `https://` or `http://localhost` addresses; CodeAlta's own clients come back to `127.0.0.1`. A provider
  that compares the port of a loopback redirect (Zitadel) gets a fixed port from the owner, kept with the settings and
  offered in the list of methods: the desktop reads it there and listens on it (or says the port is in
  use), and the server refuses a start whose redirect uses another port. The port is not in the approval digest: it
  changes where the code comes back on the device, not who signs in. A program of the computer can take a fixed port
  before the desktop as it could a random one, only more easily: the desktop then refuses to start the sign-in.
- **Who is let in.** The owner may name the **email domains** and the **tenant ids** a provider lets in. The server
  checks every company sign-in, a person's first and the next ones: a tenant named must be the token's
  `tid`; a domain named must be the one of its `email` claim with `email_verified` true (never `preferred_username`).
  An identity outside is refused and audited, and no person is made for it. Some providers serve more than one company,
  so the server needs whom they let in: Google its domains (anyone has a Google account), Entra ID with several tenants
  its tenant ids (its emails are not verified); Entra ID with one tenant lets in its own. Any other provider saved with
  none named lets in **every account** it signs in (`EveryAccount` in the stored settings): the owner's choice, for a
  provider whose accounts they decide, such as their own Authentik or Keycloak; the window warns of it, and each new
  computer still waits for an approval. Settings saved before this choice existed, with none named, still let nobody
  in, until the owner saves them again.
- **Enforcement**: the organization requires its company sign-in, and no other way signs a new device in, except
  the passkey of one **break-glass Owner**, who must have one before the organization requires company sign-in.
- People are created at their first sign-in, with the **role of new people** the owner chose (member unless changed;
  auditor, guest or admin). Before sending a role change for approval or saving it, the client checks
  `supportsNewPersonRole` on the server's settings: an older server would ignore the role and admit members instead.
  The groups of each sign-in are kept with its login, and map
  to roles by **group id** (Entra app roles rather than group claims, which overflow past 200 groups): at each company
  sign-in the widest mapped role applies, and the role of new people for someone in none. With groups named, the owner
  may instead **refuse** the people in none (`refuse`): no person is made, and one already made is refused at their
  next company sign-in. No group makes, unmakes or refuses an owner, so the break-glass owner
  never depends on the provider; machines follow the new role once a signer signs the access document.
- **One person per account.** An owner links their own company account from **Link…**, as any other way in. A company
  account that signed in before being linked made a second person; removing that person in People and access suspends
  it, and linking the account then moves it to the person who links it, in the same write that checks the holder is
  suspended, audited (`sign_in.link`, with the person it came from). An account held by an active person is refused
  (`sign_in.linked_elsewhere`).
- **SCIM 2.0** (users, groups) deprovisions without waiting for a sign-in: the person is suspended, their devices and
  delegations revoked, their sessions on team machines stopped, the audit trail kept (milestone 5).

### Tailscale as identity at home

Behind `tailscale serve`, the server receives the tailnet user (`Tailscale-User-Login`); for a direct connection it
can ask the local Tailscale client (`WhoIs`). An owner may let tailnet users of their household sign in that way. It
authenticates only: what they may do is still CodeAlta's. Tailscale's free plan is for non-commercial use.

### The server as identity provider

- **ASP.NET Core Identity**'s passkey handler runs the WebAuthn ceremonies of the server's sign-in page, for
  discoverable credentials; the passkeys are kept with the people. **OpenIddict** (Apache 2.0, on .NET 10) is the OAuth
  and OpenID Connect server once the server issues tokens of its own: authorization code with PKCE, device
  authorization (RFC 8628), refresh, token exchange (RFC 8693). A sign-in issues none: its result is the single-use
  grant above, held in memory for minutes. Duende is excluded (licence cost and redistribution terms); Keycloak, Zitadel, Authentik or
  Pocket ID can be the *external* provider of a company, never a dependency of a home install.
- Access tokens live 5 to 15 minutes; refresh tokens are bound to the device key; every request carries a proof of
  possession of the device key (DPoP-style, RFC 9449). Mutual TLS is an option for organizations that control their
  network edge (Tailscale Serve, tunnels and cloud load balancers terminate TLS before the server).

### Enrolling nodes

- **Interactive**: the device code above, approved by the owner, who chooses the spaces, labels and owner (a person
  or a team).
- **Unattended** (a script, an image, a cloud pool): an **enrollment token**, single use, valid 10 minutes to 24 hours,
  bound to an owner, spaces and labels, shown once, optionally bound to the fingerprint of the server's key.
- Then always: the node makes its key; the server records the node and gives it a short credential it renews by
  proving possession of the key. No reusable secret remains. The node is a member of the fleet only once a controller
  device signed its key into the device list: its owner's for a personal machine, a signer's for a team machine
  ([security](security-and-privacy.md#the-device-list)). A node is an execution device: it never signs another device,
  a delegation for others or a policy.
- Revocation marks the node revoked **and** drops its connection. A node offline for longer than a set time needs a
  new approval.
- At connection, a node declares its capabilities (sandbox, tools, providers); **hosting sessions for others** is a
  separate consent.

## Roles and permissions

Ownership, roles, grants and what each node decides are in [access control](access-control.md).

## Confirming dangerous actions

Enrolling a machine, changing who may start sessions where, loosening a policy, adding a signing device, exporting
the audit log, changing SSO, revoking everything: each asks for a fresh confirmation (a passkey with user verification,
or an approval on another of the person's devices), valid 10 to 15 minutes. A household owner therefore keeps one
account: no separate administrator account, and a stolen browser session or a hijacked agent cannot reconfigure the
fleet.

Changing the company sign-in (its provider, secret, domains and tenants or every account, the roles its groups give,
the role of new people, whether it is on or required, the break-glass owner) needs it today, one way or the other, each working once:

- **Sign in again**: the owner's controller device signs in with a method linked to its person (purpose `confirm`, a
  passkey, a linked account or the company's own sign-in), which gives a single-use confirmation bound to that device
  for 10 minutes. An account is asked to authenticate again at its provider, not to reuse the session the browser keeps
  there (`prompt=login` for Microsoft, `max_age=0` for Google, both for the others), and its ID token must carry an
  `auth_time` of the sign-in: a token without one confirms nothing, since the request is in an address the device may
  change. Microsoft's authorities send it only to an application whose registration adds the optional claim `auth_time`
  to its ID tokens. GitHub's device flow has no such request, so its code is entered at GitHub as for any sign-in.
- **Approve on another device**: the device asks for an approval of exactly this change; another approved controller
  device of the same person is shown every field of the change (the client secret by its SHA-256 only), recomputes its
  digest itself, refuses one that does not match, and signs that digest only if the server still holds the change it
  showed. The approval binds to the change and to the device that asks,
  lasts 10 minutes and is audited with its signature; the server cannot have it sign another change than the one shown.

A signed request alone is not enough, and a refused change does not use the confirmation up.

## Agents acting for people

- A session acts for its person. Its authority on another machine (a child session, a message) comes from a
  **delegation signed by a controller device of that person**: a standing one, made when the person allows
  agent-started sessions ("sessions of my Work space on the Windows PC may start sessions on machines labeled `macos`,
  sandboxed, until this date"), presented with the request that the requesting node signs. The target node checks the
  chain itself: the person's device in the signed device list, then the delegation's audience, capabilities, expiry
  and revocation generation, then the requesting node's signature. A child's delegation is never wider than its
  parent's, and chains have a maximum depth.
- **Server tokens** (RFC 8693 token exchange, subject the person, actor the session) attribute calls to the server's
  API and open server resources; they never carry the authority to run anything on a machine.
- The audit log reads the chain: "session S on the Windows PC, for Alex, started session T on the Mac mini".
- Agents never answer a permission request or a question for a person, and a message from an agent never changes a
  setting ([security](security-and-privacy.md#remote-execution)).

## Spaces and servers

- A space links to at most one server (address, organization, person, device). Different spaces can link to
  different servers: Work to the company, Personal to the home server, Default to nothing.
- Each link has its own device key: the company and the home server cannot correlate the same laptop.
- A link publishes the space's projects, its machines' inventory for that space, and the metadata of its sessions
  that are not Private ([security](security-and-privacy.md#what-the-server-sees)).
- Unlinking a space withdraws the facts and statistics of its sessions from that server, and its key seals nothing
  more there. Leaving a server withdraws everything the machine published there (facts with their sealed metadata,
  statistics, inventory, run reports), its copies of keys and the automations given to it through that server; a
  controller device that is not the last one also signs its own removal from the device list, so its keys get new
  epochs. Local sessions stay as they are.
- In the file of the space (proposal):

```yaml
fleet:
  server: https://fleet.contoso.example
  organization: contoso
  sharing: managed        # private | managed, set by the organization
```

## Profiles and avatars

- A profile has a display name, verified emails, an avatar, a time zone and a presence preference.
- The avatar is, in order: one the person uploaded; the picture of a linked sign-in (Google `picture`, Microsoft
  photo, GitHub avatar); **Gravatar** (from the SHA-256 of the email, fetched and cached by the server so that
  Gravatar never sees who looks at it); the initials.
- Without a server, the local profile uses the initials unless the person turns Gravatar on: staying local means no
  call to any service.
