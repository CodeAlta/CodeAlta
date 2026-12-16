---
title: A company sign-in that is easy to set up on a self-hosted server
status: in-progress
created: 2026-12-12
summary: Setting up an SSO of one's own takes an address, a client id and a secret; the owner links their own account, and repairs the second person an earlier sign-in made. Companies keep domains, tenants and groups, and may refuse anyone in no group.
---

# A company sign-in that is easy to set up on a self-hosted server

The company sign-in (SSO) was made for a company with one email domain. Two kinds of servers do not fit it: a server of
one's own with one's own identity provider (Authentik, Keycloak, Authelia...), and a company that lets in partners or
contractors with other domains. They hit these problems today:

1. **An owner cannot link their account to the SSO.** The interface does not offer it. An owner who signs in with it on
   another computer becomes a *second person*, a plain member, and nothing repairs it.
2. The window asks for an **issuer** where providers show a *discovery URL*, and for **tenant ids** that only Entra ID has.
3. **Email domains are required**, even when the provider only has accounts its owner created. A company with external
   people must find and list each of their domains, with no hint that several are allowed.
4. The redirect to register at the provider is a line of small print, the same for every provider.
5. Someone in no group is always a **member**. A company cannot say "no group, no access".

Once this is done, an SSO of one's own takes **an address, a client id and a secret**. A company can still restrict by
domain, tenant and group. Nothing changes for an organization already set up.

## What changes

### The window

**Settings** > **Fleet** > **Server** > **Sign-in** > **Change…**:

```text
Company sign-in                                                        [on]
  Provider address   https://auth.example.com/application/o/codealta/
                     ✓ Found (issuer, sign-in page, keys)
  Client id          codealta            Client secret   ••••

  Register this redirect at your provider
    http://localhost/callback                                       [Copy]
    If your provider checks the port: http://localhost:\d+/callback [Copy]

  Email domains      (optional)   contoso.com, partner.com
                     ⚠ With no domain, anyone who has an account at this
                       provider can ask to join (see part 2).

  Role of new people [Member v]

  > More: name shown, groups and roles, require company sign-in
```

That is all a provider of one's own needs. The rest is under **More**, closed until it is used.

### 1. One address, read at once

**Provider address** takes the issuer or the discovery URL as the provider shows it; `/.well-known/openid-configuration` at
its end is removed. The server reads it while the window is open, so that a wrong address shows before saving.

### 2. Who can sign in: simple by default, strict where needed

One rule: **email domains are optional**. Empty, every account of this provider can ask to join. The server makes the
exceptions by itself, from the address:

| Provider (from its address) | What the window asks |
| --- | --- |
| Your own (Authentik, Keycloak, Authelia...) | Nothing more. Domains if you want them |
| Entra ID, one company (`login.microsoftonline.com/<tenant>/v2.0`) | Nothing more: the tenant is taken from the address |
| Entra ID, several companies (`/organizations/v2.0`) | The tenant ids, required |
| Google (`accounts.google.com`) | The email domains, required: anyone has a Google account |

So **Tenant ids** only shows for Entra ID with several companies. A company still has every lock it has today, plus the
group rule of part 4.

**Several domains** are allowed, for a company that lets in partners or contractors: `contoso.com, partner.com`. The
field says so in its example. On Entra ID with one tenant, external people invited as guests of that tenant sign in
through it, with no domain to list.

**No domain is the owner's choice, with a warning that says why.** It shows as long as the field is empty, and it is
repeated in the confirmation of the change:

> ⚠ **Anyone with an account at this provider can ask to join.** Leave this empty only if you decide who has an account
> there, as with your own Authentik or Keycloak. On a provider where anyone can make an account, name your domains.
> Each new computer still waits for your approval, and you can require groups below.

Nothing is refused: the owner reads the reason and decides.

### 3. One's own account, linked and repaired

**Link…** gains **Link My SSO** (the name shown), for anyone whose server offers the company sign-in. The server already
accepts this link; only `linkableMethods` in `signIn.ts` leaves it out. When an owner saves a company sign-in and has not
linked their account, the card of the server says so:

> **Link your own account.** Otherwise, signing in with My SSO on another computer makes a second person. **[Link My SSO]**

**Repairing a second person that already exists**, in two moves the owner already knows:

```mermaid
flowchart LR
    A["People and access:<br/>remove the second person"] --> B["Its computers are revoked,<br/>what it owned goes to the owner"]
    B --> C["Link My SSO, from<br/>the owner's computer"] --> D["The account moves<br/>to the owner"]
```

Today the second step fails with `sign_in.linked_elsewhere`. It now succeeds when the person who holds the account is
**suspended**: the account moves to the person who links it. Linking already asks to sign in with that account and to
confirm with a way in one has, so only the account's real holder can take it. The refusal for an active person says to
remove them first.

### 4. Roles, and people in no group

One setting, whose label follows the groups:

| Groups named | Label | Choices |
| --- | --- | --- |
| None | **Role of new people** | Member (default), Auditor, Guest, Admin |
| Some | **People in no group** | The same, or **Cannot sign in** |

- The role is given at the first company sign-in. When groups are named, it also applies at each sign-in to someone in
  none of them, as `member` does today.
- **Cannot sign in** refuses the company sign-in of someone in no named group: no person is created, and an existing one
  is refused at their next sign-in. Computers already approved keep working: removing a person is done in **People and
  access**, as today.
- **Admin** shows a warning; with no email domain named, it says that any account of the provider could become admin
  once approved.
- **Owner** is never given this way, and owners are never refused by a group rule: no group makes or unmakes an owner,
  so the owner never depends on the provider.

### 5. The redirect to register

A box with **Copy**, and one line of help that follows the provider: the **Web** platform and the optional claim
`auth_time` for Entra ID, the type of client for Google, a pattern for the providers that check the port.

### What is stored, and the settings already saved

The settings are one JSON document in the table `sign_in_settings`, one row per organization. Two fields are added, and
the server fills them:

```csharp
// CompanySignInSettings and CompanySignInDto gain (null: keep what is set):
string? NewPersonRole = null;   // "member", "auditor", "guest", "admin", or "refuse" when groups are named

// CompanyDocument, inside the server only:
bool EveryAccount;              // saved with no domain or tenant, for a provider that allows it
```

**No migration runs, and no saved setting is rewritten.** A field that is missing reads as today's behaviour, so a
server that updates signs the same people in, with the same roles, until its owner changes something:

| Saved today | After the update | When the owner next saves |
| --- | --- | --- |
| Email domains, tenant ids | Same accounts let in | Kept as they are |
| Entra ID with one tenant and its tenant id | Same | The tenant is taken again from the address, as its GUID; the same accounts are let in |
| Groups claim and roles from groups | Same; shown under **More** | Kept |
| No role of new people (field missing) | `member`, as today | `member` unless changed |
| Settings from before domains were required (none named) | Still nobody let in, as today | The window shows the warning of part 2; saving empty is then the owner's choice |
| Client secret | Untouched: it is in its own sealed column | Untouched unless a new one is typed |
| Company accounts and their people | Untouched | A second person is repaired only when the owner does it (part 3) |

Turning on "every account" or changing the domains counts as a change of who is let in, as today: it asks the owner to
confirm, and a company account counts again as someone's last way in only once it signed in under the new settings
(`CompanyGeneration`).

**Computers of two versions:**

- An older desktop reads the settings without the new fields. It shows "every account" as an empty domain field, which
  its own form refuses to save until a domain is typed: it cannot turn the choice off without the owner seeing it. It
  sends no role of new people, which keeps the one set.
- An older computer asked to approve a change refuses one that uses a new field (step 6).
- **Going back to an older server** with "every account" saved refuses every company sign-in, of new and known people,
  since it finds no domain. Computers already approved keep working; the owner names a domain or updates again. The
  release notes say so.

## Steps

- [x] 1. **Link the company account.** `linkableMethods` and the menu (`signIn.ts`, `FleetSignInSettings.tsx`). `FleetSignInSettingsResult` gives every person, not only owners, the methods the server offers (`GetMethodsAsync`), so that the entry shows only where it works. The reminder on the card for an owner with no company account linked.
- [x] 2. **Repair a second person.** `LinkLoginAsync` (`SqliteCoordinatorStore.SignIn.cs`) moves an account held by a suspended person, in the same write that checks it, with an audit entry `sign_in.link` that names the person it came from; the message of `sign_in.linked_elsewhere` for an active one.
- [x] 3. **The address**: the discovery URL accepted (`SetSettingsAsync`), and a new endpoint for an owner that reads it without saving (`ProbeAsync`), with the rate limit of the sign-in settings. For Entra ID with one tenant, the tenant is taken from the issuer of the discovery document (always the GUID) and stored as the allowed tenant.
- [x] 4. **Who can sign in**: `SetSettingsAsync` accepts no domain and no tenant except for Google and Entra ID with several tenants, and stores `EveryAccount`; `Admit` lets in every account then, with no confirmed email needed. It counts as a change of who is let in (`ChangesCompanyAdmission`, `ChangesCompanySignIn`) and is in the audit log.
- [x] 5. **Roles and people in no group**: `NewPersonRole` used by `ResolvePersonAsync` for a new person and by `GroupRoleMapper` for someone in no group; `refuse` accepted only with groups named, and owners never refused.
- [x] 6. **The approval from another computer**: `NewPersonRole` and "every account" in `SignInChangeDto` and as lines of `approvalLines`. The new fields are left out of the JSON when null (`JsonIgnore`, `WhenWritingNull`): the digest is made from that JSON, where null fields are written today, so computers of two versions would otherwise disagree on every change.
- [x] 7. **The window**: the layout above, **More** closed by default, the redirect box, the warning of an empty domain field (in the window and in the confirmation of the change) and of an admin role, `signInDraftProblem`, the RPC (`FleetServerRpc.SignIn.cs`), the texts in the six languages (`signInMessages.ts`). Try the redirect with Authentik, Keycloak, Authelia, Entra ID and Google, and write only what was seen to work.
  - Not tried by hand yet: the redirect box says only what is known to work (`http://localhost/callback` on any port; on Entra ID a **Web** redirect and the claim `auth_time`). The line for Google and the pattern for providers that check the port wait for those trials.
- [x] 8. **Documentation**: `site/docs/fleet/server.md` (Sign-in methods: a complete example with a provider of one's own, one for a company, and the repair of a second person) and `doc/fleet/identity.md` (Company SSO).
- [x] 9. **A fixed port for the redirect** (added 2026-12-16, after a trial with Zitadel, which compares the port of a loopback redirect). The owner may fix a port (1024–65535) in the window, under the redirect, empty by default: the server keeps it with the settings (`RedirectPort`: null keeps it, 0 clears it), offers it in the list of methods and refuses a start whose redirect uses another port (`sign_in.invalid_redirect`). The desktop reads it there at each SSO sign-in and listens on it, or says the port is in use (`sign_in.port_taken`). The window shows `http://localhost:<port>/callback`, and says when an older server kept no port. Not in the approval digest: it does not change who signs in.

One commit per step. Steps 1 and 2 are useful alone and could be released first.

## How it is verified

- [ ] `dotnet build`, then `dotnet test --no-build` and `npm test` at the same time, and `lunet build` in `site/`: all pass.
  - 2026-12-15: build, `npm test` (3781), `lunet build`, `CodeAlta.Server.Tests` (339) and the desktop `FleetSignIn*` tests pass. Five tests fail every time, in code this work does not touch: three `AgentSession_CompactAsync_*` and `ShellCommandTool_BoundsOutputCollectionAfterShellExits` (`CodeAlta.Tests`), `ATrustTakenBack_ClosesEveryViewOfTheCopy_*` (`CodeAlta.Desktop.Tests`): they fail on 5.1.0 too (task `dsth`).
- [x] Server tests, who can sign in: every account with no domain, with and without a confirmed email; refused with no domain for Google and for Entra ID with several tenants; the tenant taken from a one-tenant Entra ID address; settings of the version before still let nobody in.
- [x] Server tests, roles: each role for a new person, with and without groups; `refuse` for a new and an existing person in no group; an owner in no group still signs in and keeps their role; `refuse` refused without groups.
- [x] Server tests, repair: an account moves from a suspended person and not from an active one; the sign-in with that account then gives the owner; audit entries.
- [ ] Settings already saved: documents written by the version before (domains only, tenants only, both, with groups, none named) are read by the new server and let in the same accounts with the same roles; saving them again unchanged gives the same answers.
  - Tested for a document with none named (it still lets nobody in). The others keep their format and gain only fields that are missing from them, which read as before; no test writes them in the old form yet.
- [x] Old and new together: an older computer asked to approve a change that uses a new field refuses it rather than signing it blindly.
- [ ] By hand on Entra ID with one tenant: a guest of another company, invited in the tenant, signs in with no domain listed.
- [ ] By hand, with a provider of one's own: set up from nothing with the window alone, link the owner, join a second computer as the owner, then repair a second person made on purpose.

## Decisions

| Decision | Choice | Why |
| --- | --- | --- |
| Email domains | Optional, except for Google and Entra ID with several tenants | Simple for a provider of one's own; the server makes the exceptions, so nobody has to know them (decided in review) |
| No domain named | Allowed, with a warning that gives the reason | The owner decides, knowing the risk (decided in review) |
| Entra ID with one tenant | The tenant comes from the address | It is already in the address the owner types |
| Admin as the role of new people | Offered, with a warning | Decided in review |
| People in no group | May be refused | What a company asks; decided in review |
| Owners and the group rule | Never refused, never made | The owner must not depend on the provider |
| Repairing a second person | Remove it, then link | Reuses what removing a person already does with its computers and what it owned; no merge to write |
| Port of the redirect | Chosen at each sign-in, unless the owner fixes one | A fixed port may be taken, so it is optional; Zitadel compares the port and accepts no pattern (step 9) |

## Risks

- **Going back to an older server** after choosing "every account" refuses all company sign-ins until a domain is named. Said in the release notes; computers already approved keep working.
- **Going back to an older server** after choosing **Cannot sign in** (or another role of new people) lets the people in no group in again, as members: an older server does not read the field. To say in the release notes with the case above.
- **An older desktop** facing "every account" cannot save any change of the sign-in (a method, required or not) without naming a domain, which ends "every account": its form needs one. The owner changes them from an updated desktop.
- **An older desktop** cannot remove the last group while **Cannot sign in** is chosen: it sends no role of new people, and refusing needs groups. The server refuses the change and says why; the owner changes it from an updated desktop.
- **A newer desktop and an older server**: the server saves the rest and ignores the role of new people; the window says so ("This server keeps no role of new people").
- **A provider anyone can join** (a public Auth0 or GitLab) with no domain named lets anyone ask to join. It cannot be recognized by its address: the warning of part 2 says why it is dangerous, the owner decides, and each new computer waits for an approval.
- **Cannot sign in** with a provider that sends no groups would refuse everyone but owners. The window says it when the groups claim of the owner's own sign-in was empty.
- **A fixed port** (step 9): an older desktop does not read it and comes back on another port, which the server refuses: it must be updated. An older server does not keep it; the window says so. Another program may hold the port on a computer: the desktop says which port to free. A server reached through a private tunnel that the desktop cannot ask for its methods falls back to a port chosen at the sign-in, which the server then refuses, saying to sign in again or to update. The settings card keeps the methods it read a minute, since it reads them with each poll and the server limits how often one address reads them.
- **An owner who links the wrong account** cannot remove it: a company account has no **Remove**. The provider asks which account to use, and the card names the one linked.

## Out of scope

- Merging two active people, with their computers and automations.
- Removing access as soon as someone leaves a group (it waits for their next sign-in, and their computers keep working): SCIM, as planned.
- SAML, and other names than "company sign-in" in the interface.

<details><summary>Evidence</summary>

- `SignInTests.cs` links a company account to an owner (`FleetSignInPurposes.Link`): the server side works. `signIn.ts` lists `passkey`, `microsoft`, `google` and `github` only.
- `ResolvePersonAsync` creates a `member` for a company account linked to nobody; linking it later gives `sign_in.linked_elsewhere` (`LinkLoginAsync`). Removing a person (`AccessService.Deprovision.cs`) suspends them and revokes their computers, and keeps their accounts.
- `SetSettingsAsync` refuses a company sign-in without a domain or a tenant, and one on Entra ID without a tenant; `Admit` lets nobody in when both are empty, which covers settings of older versions.
- `IsTenantTemplate` tells the several-tenant addresses of Entra ID (`organizations`, `common`) from the one-tenant ones.
- `GroupRoleMapper` gives `member` to someone in no named group and never touches an owner.
- `FleetLoopbackRedirect` listens on a free port, on `localhost` for a company.

</details>
