---
title: Jira plugin
---

# Jira plugin

Many projects keep their code on GitHub or GitLab and their issues in Jira. The built-in Jira plugin brings a Jira project's issues into CodeAlta: in the [Issues tab](../issues.md), for agents, and as a trigger of [automations](../automations.md).

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-issues-jira.webp" alt="The Issues tab of CodeAlta Desktop with the issues of three Jira projects, the choice of one project and one issue open" loading="lazy">
  <figcaption class="small text-secondary mt-2">The issues of three Jira projects in the Issues tab, beside those of the repository. The list next to **Jira** chooses one project.</figcaption>
</figure>

## Turn it on for a project

Jira is turned on per project. Add this to the project's `.alta/issues.toml` (the file that also holds the team's [views of the Issues tab](../issues.md#views)) and commit it:

```toml
[jira]
site = "example.atlassian.net"
project = "ALTA"
```

{.table}
| Key | What it is |
|---|---|
| `site` or `url` | Your Jira HTTPS base URL or host name. Include the context path if Jira is not at the root. |
| `project` | The key of the Jira project: the letters before an issue number, as in `ALTA-12`. |

For Jira Cloud (`*.atlassian.net`), the first time a project needs Jira, CodeAlta downloads the Atlassian CLI (`acli`) into `~/.alta/cache/jira` and says so in a notice. Nothing is downloaded for other projects.

### Several Jira projects

A repository can hold the work of several teams, each with its own Jira project. Name the others in `projects`:

```toml
[jira]
site = "example.atlassian.net"
project = "ALTA"
projects = ["PLAT", "TEAM"]
```

- Their issues are listed together, most recently updated first; the key (`PLAT-7`) tells the project.
- In the Issues tab, the list beside **Jira** shows **All projects** or one of them.
- New issues go to `project` (here `ALTA`), or to the first of `projects` without it. An agent creates an issue elsewhere only when you name the project, and never outside the list.
- All projects are on the same site; 20 at most are read.
- When your account cannot see a project, the tab lists the others and names the missing one.

## Sign in

### Jira Cloud

Cloud uses the sign-in of the Atlassian CLI.

**In the browser.** Run **Jira: Sign in** from the search (`Ctrl+P`). A terminal opens, the browser asks you to allow the Atlassian CLI, and the terminal asks for the site. Then reload the Issues tab.

**With an API token**, without a browser. Create a token in your [Atlassian account](https://id.atlassian.com/manage-profile/security/api-tokens) and set two variables before you start CodeAlta:

```sh
export JIRA_EMAIL=me@example.com
export JIRA_API_TOKEN=...
```

To use other names, add `email` and `token_env` to `[jira]` in the project's `.alta/local/issues.toml`, which is yours and kept out of git:

```toml
[jira]
email = "me@example.com"
token_env = "MY_JIRA_TOKEN"
```

- Your file wins over the team's file only when it is local and untracked. If Git tracks it, untrack it and add it to your ignore rules, or use Space Identity instead.
- The token stays in your environment; CodeAlta writes it nowhere.
- `email` and `token_env` are read only from your file or from the [Jira account of a space](#the-jira-account-of-a-space), never from the team's file: a clone of the repository must not choose which token is sent to its site.
- CodeAlta writes `.alta/local/.gitignore` (with `*`) the first time it saves a view of yours. If you write this file first, create that `.gitignore` yourself.
- When either file is not valid TOML, Jira is off for the project. If a file declares Jira, the Issues tab still shows **Jira** and names the file to fix.

**Jira: Status**, in the search, says whether Jira is ready and what is missing.

### Jira Server or Data Center

Create a **Personal access token** in your Jira profile. In `.alta/issues.toml`, set `project` as above. Put the server address and token variable in `.alta/local/issues.toml`:

```toml
[jira]
url = "https://jira.example.com/jira"
token_env = "MY_JIRA_PAT"
```

Set `MY_JIRA_PAT` in CodeAlta’s environment, or use `token_env = "${secret:MY_JIRA_PAT}"` to read a CodeAlta secret, including one kept in a vault. Without `token_env`, CodeAlta checks `JIRA_API_TOKEN`, then `ATLASSIAN_API_TOKEN`. Never put the token itself in either file.

Use a dotted DNS hostname, even on an intranet (for example `jira.corp.example`, not `jira` or an IP address). A host alone (`site = "jira.example.com"`) defaults to HTTPS. Include any port and context path. Confirm the destination in your local file or with a matching Jira site in your space identity: a committed site alone cannot receive a PAT. CodeAlta sends the token as `Authorization: Bearer` to that site's REST API v2. It needs no email, CLI download or browser sign-in, and does not follow redirects.

Run **Jira: Status** to check the token. For HTTP 401, check that the token belongs to this server and has not expired. For HTTP 403, check the account’s permissions. For HTTP 404, check the URL, including its context path, and whether the account can see the issue.

### The Jira account of a space

The **Jira** card in a [space's](../spaces.md#identity) **Identity** gives the site, email and token variable for its projects, which then need only `project` in `[jira]`. What the project writes wins. For Jira Cloud, the Atlassian CLI keeps one login per computer: when two spaces use two accounts, their sessions take turns and the CLI switches.

`spaces` in `[plugins.jira]` of `~/.alta/config.toml` keeps the plugin to some spaces (see [What a space has](../spaces.md#what-a-space-has)).

## What you get

- **The Issues tab** shows Jira beside the repository's service. Choose **Jira** next to the project to list, filter and read issues with their comments, open one in Jira, or start a session on it.
- **Agents** read issues with `alta issue` and change them with `alta jira` when you ask:

  ```text
  Create a Jira bug for the crash we just found, then move ALTA-12 to In Progress.
  ```

  ```text
  Create a Jira story in PLAT for the new build cache.
  ```

- **Automations** can start when an issue of any of the project's Jira projects is created or updated: the **Jira issue** trigger. CodeAlta checks Jira every five minutes.

## Turn it off

Set `enabled = false` in the project's `[jira]`, and remove any `[plugins.jira]` table from its `.alta/config.toml` (removing `[jira]` alone brings that older table back). `enabled = false` in your `.alta/local/issues.toml` turns Jira off for you alone.

## Earlier configuration

Projects used to name Jira in `[plugins.jira]` of `.alta/config.toml`. That table is still read while `.alta/issues.toml` names no `site`, `url`, `project` or `projects`, and **Jira: Status** says where it belongs now: `site`, `project` and `projects` in `[jira]` of `.alta/issues.toml`, `email` and `token_env` in `[jira]` of `.alta/local/issues.toml`. CodeAlta does not move it, since that changes a file of the repository.
