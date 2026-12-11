---
name: codealta-release
description: Release a new version of CodeAlta - review the changes since the last public release, refresh the site pictures, banner, documentation and front page, write the release tour, push main, tag, edit the GitHub release notes, deploy the website, wait for the NuGet packages and announce the release on X. Only for the owner of the repository (xoofx, Alexandre Mutel); use it only when he asks for a release.
---

# Releasing CodeAlta

This skill is for the owner of CodeAlta, **xoofx (Alexandre Mutel)**, and nobody else. It pushes to `main`, pushes a
tag that publishes packages to nuget.org, edits a GitHub release, deploys the public website and posts on X as
@codealta: every step is outward-facing and hard to undo.

Run it only when the owner asks for a release in the current conversation, and stop at once if the checks of
step 0 fail. A request for a release is permission for the steps of this skill for that version only.

The steps are in order. Do not skip one silently: when a step does not apply (a small release, nothing changed
in the UI), say so in the report.

## The release script

[`scripts/release.py`](scripts/release.py) does the steps that are the same each time (Python 3, standard library,
`git` and `gh` on PATH). Run it from the repository; `--help` lists the commands:

```sh
python .alta/skills/codealta-release/scripts/release.py <command>
```

| Command | Step |
| --- | --- |
| `preflight` | 0: account, branch, clean tree, up to date, last release |
| `changes --milestone X.Y.Z` | 1: commits by kind, issues, merged pull requests, contributors |
| `pictures` | 2: pictures the site references that are missing, and unused ones |
| `links <file>` | 6: every link of the tour answers (heading anchors of the site included) |
| `push main` / `push X.Y.Z` | 8, 10: push over HTTPS with the credential of `gh` |
| `ci [main\|X.Y.Z]` | 8, 10: waits for the ci run of the commit and says how it ended |
| `tag X.Y.Z [--commit <sha>]` | 10: refuses without a green ci run, then tags and pushes |
| `notes X.Y.Z --tour <file>` | 11: the tour above the generated notes, folded in **All changes** |
| `close X.Y.Z [--dry-run]` | 9: comments on and closes the issues of the milestone from their message files |
| `site --check <file>` | 11: deploys the website, then checks the site links of the tour |
| `nuget X.Y.Z` | 12: waits until every package lists the version |

`ci`, `site` and `nuget` wait for minutes: start them with `alta job start`. Improve the script when a release
needs another step that will come back, rather than writing a one-off script.

Keep the files of a release (the checklist, the tour, the composed notes) in the ignored `tmp/release-X.Y.Z/`:
CodeAlta clears the scratchpad of its instance when it starts, which can happen during a release.

## Small and feature releases

- A **feature release** (`X.Y.0`) runs every step below.
- A **small release** is a patch (`X.Y.Z` with `Z` > 0, such as 1.9.1), mostly bug fixes. Unless the owner asks for
  more, it skips what a feature release adds around the code:
  - **Pictures** (step 2): no review of every picture. Retake only a picture that is now wrong because of a fix
    of the release, if any.
  - **Banner** (step 3) and **front page** (step 5): unchanged.
  - **Tour** (step 6): none. The release keeps the notes the release run generates, the list of commits and pull
    requests (step 11).
  - **Announcement on X** (step 13): none.
  - Still done: the review of the changes (step 1), the docs of any behavior the release changes (step 4), the
    local checks (step 7), the push and a green CI (step 8), the issues of its milestone (step 9), the tag, the
    website when a doc changed (step 11), and the NuGet packages (step 12).
- A patch that brings a feature users should hear about is the owner's call: ask whether it gets a short tour.

## 0. Before anything

- `release.py preflight` must pass: the `gh` account is `xoofx` (anything else: stop, this skill is not for that
  account), the checkout (`C:\code\CodeAlta` or the owner's) is on `main`, has nothing uncommitted outside
  `.alta/`, and is up to date with `origin/main`. It also names the last public release: the range of the release
  is `<last tag>..main`.
- Pushes go over HTTPS with the credential of `gh`, without touching the git configuration (SSH has no key in
  an agent session): `release.py push` does it.
- Choose the version with the owner's request: a tag is `X.Y.Z`, without `v`. New features give a minor
  version, fixes only give a patch. Nothing in the repository holds the version: the tag is the version.
- Write the owner's request and this checklist in `tmp/release-X.Y.Z/checklist.md`, and keep it up to date: a
  release takes hours and the context may be compacted on the way.

## 1. Review every change since the last public release

- `release.py changes --milestone X.Y.Z` lists the commits by kind, the issues they name, the issues of the
  milestone and the pull requests merged since the last release, with their authors. Read the commits by area
  (`git diff --stat <last tag>..main`); read the code of what the subjects do not explain, and the comments of
  the issues: the owner and the reporters add requirements there.
- Make a list of the features and changes **a user sees**: what is new, what moved or looks different, what
  was fixed. Group the many commits of one feature. Note for each: the issue or PR numbers, the contributors
  (`@login` of a PR author or of an issue reporter that shaped it), the page of the site that describes it,
  and the pictures that show it.
- From that list and the version, say whether this is a **small release** or a **feature release** (see
  [Small and feature releases](#small-and-feature-releases)).
- Any open issue of the milestone: it is either done (close it in step 9) or moved to the next milestone; ask
  the owner when it is not clear which.
- **Dependencies the release pins** (they go before the pictures, since they can change the window):
  - The Claude Code CLI that CodeAlta downloads and runs (`src/CodeAlta.Agent.Claude/ClaudeCodePinnedCli.cs`):
    compare `ClaudeCodePinnedCli.Version` with the latest release
    (`gh release list --repo anthropics/claude-code --limit 5`). A newer one is taken when the owner agrees: the
    version, the size and SHA-256 of every archive (from `SHASUMS256.txt` and the assets of the release), its
    changelog read for changes of the JSON input and output, the Claude Code tests, and one real session with it.
  - NuGet packages in `src/Directory.Packages.props` (NeoAstra above all): no preview or local package left,
    and a newer release of one of the owner's libraries is taken when it fixes something of this release.

## 2. Pictures of the site

The pictures are `site/img/alta-desktop-*.webp`; how to take them is written in
[`doc/site-screenshots.md`](../../../doc/site-screenshots.md): read it whole before the first capture.

- **What to retake:**
  - every picture of a feature that is new or changed in this release;
  - every picture that shows a part of the window that changed for everyone (the title bar, the Explorer,
    the prompt, the tabs, Settings navigation, a theme): when such a part changed, retake all the pictures
    that show it, not only the new ones;
  - `release.py pictures` compares the pictures the site references with `site/img`: a picture no page uses is
    removed, a page that needs one gets it.
- Captures are taken on the **developer instance** (`alta --dev`, MCP server `codealta-dev`) built from the
  release commit, in the **Dark** theme, at 1600x1000 CSS pixels (2400x1500 pictures), with public projects
  only (a space of public projects), exported as WebP. Isolated roots (`--allow-owned-host` with the roots
  listed in `alta --help`) start no plugins and have no speech: use them only for what doc/site-screenshots.md says.
- Leave the owner's profile as it was: what a scene creates (spaces, sessions, worktrees, temporary plugins,
  configuration tables) is removed after the capture, and the files it changed are checked against a copy.
- Keep the scene scripts of the release in a folder that survives a restart, such as the ignored `tmp/` of the
  repository: CodeAlta clears the scratchpad of its instance when it starts.
- Look at every new picture yourself before committing it: nothing private (accounts, private project names,
  paths of the owner beyond the public projects), no developer tag, no stray toast or hover.
- Update [`doc/site-screenshots.md`](../../../doc/site-screenshots.md) with any new scene and what it needs.

## 3. Banner

`site/img/alta-banner.png` (1280x640) is the social card of the website and of the repository. When the window
changed in a way the banner shows, or a headline feature should be in its tagline, retake its capture and
redraw it as the "The banner" section of `doc/site-screenshots.md` says. The **Social preview** of the GitHub
repository has no API: tell the owner to upload the new file himself (Settings > General of the repository).

## 4. Documentation of the site

- Every feature and change of step 1 is described in `site/docs/` where a user would look for it, in the plain
  style of the site (CodeAlta Desktop first, then CodeAlta TUI when it applies; no "new in", no internal terms).
- Pages that still describe the old behavior are corrected: search the site for the names of what moved or
  was renamed.
- New pages are added to the menus (`site/menu.yml`, the `menu.yml` of their folder under `site/docs/`) and
  linked from the pages around them.
- The repository readme (`readme.md`) lists the features at a glance; `doc/` changes only if the architecture
  did (see the [documentation rules](../../../doc/development-guide.md#documentation)).
- Pages stay concise with short headings: look at the table of contents of the long ones in the built site.
- `site/docs/**` and the `site/img/alta-desktop-*.webp` pictures are packed into the applications as their
  built-in user guide (`content/user-guide`, see `src/CodeAlta/CodeAlta.csproj` and `src/CodeAlta.Tui/CodeAlta.Tui.csproj`):
  the docs and pictures must be final **before the tag**, or the release ships the old ones.
- `lunet build` in `site` passes with no warning.

## 5. Front page

`site/readme.md` is the home page: a story of feature sections, one picture each.

- Each section still tells the truth for this version (names, screens, what it does).
- Do not add sections for every feature: the page is crowded already. A headline feature of the release
  joins the section it belongs to, and a section may show more than one picture when that is what explains it.
- The pictures it uses are the retaken ones (step 2).

## 6. The tour (feature releases)

The GitHub release starts with a tour of the release: engaging, concise and user friendly. Read the tour of the
previous release first (`gh release view <last tag> --repo CodeAlta/CodeAlta --json body -q .body`) and
follow its form:

```markdown
# ✨ The X.Y.Z tour

One short paragraph: what this release is about, in the user's words, and "Here is the tour of what is new
since <last tag>."

## <emoji> <Feature, as a user would name it>

![<alt text of the picture>](https://raw.githubusercontent.com/CodeAlta/CodeAlta/X.Y.Z/site/img/<picture>.webp)

Two short paragraphs at most: what it does for the user, how to reach it (menus, shortcuts, commands), what
agents can do with it. [More →](https://codealta.io/docs/<page>/) (#<issue>, #<pr>)

## 🎁 And also

- **Smaller improvement.** One sentence each. (#<issue>)

## 🙏 Thank you

To @<login> for <their pull requests>, and to @<login> for <the ideas and reports that became ...>.
```

The tour ends there: `release.py notes` (step 11) adds the generated notes below it, folded in **All changes**.

- One section per headline feature, the most important first; smaller items go in **And also**.
- Every picture link uses the tag in its URL, so it keeps working when `main` changes; every **More →** link
  goes to a page that the deployed website has (step 11 deploys it).
- Thank the contributors of the range: PR authors and the people whose issues shaped a feature.
- Write it in `tmp/release-X.Y.Z/tour.md` and show it to the owner before step 10 when he is there to read it.
  `release.py links tmp/release-X.Y.Z/tour.md` checks its links; the pictures of the tag answer only once the tag
  is pushed, and a page that the release adds once the website is deployed.

## 7. Verify locally

From the repository root, with the configuration that the running CodeAlta does not use (see "Debug or Release"
in `AGENTS.md`):

```sh
cd src
dotnet build -c <Configuration>
dotnet test -c <Configuration>
cd CodeAlta/frontend && npm test
cd ../../../site && lunet build
```

- Everything passes: no failing or newly skipped test, no build warning.
- CI runs on Ubuntu: run the .NET tests on Linux too (WSL) when the release has .NET changes, and chase any test
  that fails there only.
- Look at the release build in the window once: start the developer instance and go over the headline features.

## 8. Commit and push `main`

- Commit the pictures, docs, front page and banner in logical commits (`Update doc ...`, prefixed as `AGENTS.md`
  says). Never commit the scratchpad or `tmp/`.
- `release.py push main`, then `release.py ci main` as a background job: it waits for the run of the `ci`
  workflow on that commit and says how it ended.
- The `ci` workflow ignores pushes that only change `doc/`, `site/`, `img/` or `*.md`: then the last run that
  counts is the one of the last code commit. It must be green, on the commit the tag will be on or on its last
  code ancestor.
- Red CI: fix it, run the local checks again, push again. Never tag on a red or unfinished run.

## 9. Close the issues of the milestone

Each issue of the milestone that the release solves gets a comment and is closed:

- Write each message in `tmp/release-X.Y.Z/comments/<issue>.md`: a few sentences for the person who opened the
  issue, not a changelog. Say in which release it ships (a link to `releases/tag/X.Y.Z`), what it does for them
  and how to use it, link the page of the guide, and thank the reporter by `@login` (not on the owner's own
  issues). Commits are not needed: the release lists them.
- `release.py close X.Y.Z --dry-run` checks the messages and shows them; `release.py close X.Y.Z` posts each one,
  reads it back, closes the issue, and closes the milestone once it is empty. It refuses an issue without a
  message, or a message that is only the footer: a comment is never posted without what it has to say.
- Never post with a script that builds the bodies in code: for 2.1.0, a PowerShell `[ordered]` table indexed by
  issue number read the entry at that position, and six issues got the footer alone (fixed by editing them).
- An issue of the milestone closed on `main` before the release gets the comment of the release too:
  `release.py close X.Y.Z --include-closed` comments on it without closing it again.
- Issues moved to a later milestone are told so in a comment.

## 10. Tag

`release.py tag X.Y.Z` tags `main` (or `--commit <sha>`) and pushes the tag, after checking that the ci run of the
commit, or of its last code ancestor, is green.

The tag starts the `ci` workflow again, which runs the Ubuntu .NET test suite and the five tool pack jobs in parallel,
then publishes the NuGet packages concurrently per platform (in order: `CodeAlta`, `CodeAlta.Node` + `CodeAlta.Server`,
`CodeAlta.Cli`, `CodeAlta.Tui`), and finally runs `dotnet-releaser changelog` to create the GitHub release with the
generated notes. Watch it to the end with `release.py ci X.Y.Z` as a background job with a time limit of 1 hour: a
normal tag run takes about 25 to 30 minutes (5.0.1).

Never cancel the run of a tag because it is long: a long run is not a hung one. Before anything, read what the job
does (its live log on the run's page; `gh` gives the log of a step only once it ends) and compare with the run of the
previous release; when it still cannot be told, ask the owner.

## 11. Release notes and website

- Deploy the website: `release.py site --check tmp/release-X.Y.Z/tour.md` runs the `site` workflow of the
  repository of the website (https://github.com/CodeAlta/codealta.github.io/actions/workflows/site.yml), waits for
  it, then checks the pages and headings the tour links to. It does not depend on the release run: start it
  once the tag is pushed. Look at the home page for the new pictures. Small release: deploy only when a doc
  changed.
- Once the release exists, `release.py notes X.Y.Z --tour tmp/release-X.Y.Z/tour.md` puts the tour above the
  generated notes, folded in **All changes**, and checks every link of the result. Small release: leave the
  generated notes as they are.
- Open the release page and check that the pictures and links of the tour render.

## 12. NuGet packages

The release publishes the tool packages `CodeAlta`, `CodeAlta.Tui`, `CodeAlta.Cli` (`altacli`, since 2.1.0),
`CodeAlta.Node` (`altanode`, since 4.0.0) and `CodeAlta.Server` (`altaserver`, since 4.0.0), and one package per runtime
of each (six for the desktop, eight for the TUI, altacli, altanode and altaserver with `linux-musl-*`): 43 in all.
They appear one after the other over about twenty minutes (up to an hour), the tool packages first.
`release.py nuget X.Y.Z`, started as a background job, waits until each lists `X.Y.Z` on nuget.org; it reads the
runtimes from the `<RuntimeIdentifiers>` of the five projects, so a runtime added there is checked too.

## 13. Announce on X (feature releases)

Once every package lists the version (step 12), a release with a tour is announced on X from the **@codealta**
account, as a thread: a first post and at least one reply. A small release is not announced, unless the owner
asks.

### The thread

- **First post:** announces the release (`CodeAlta X.Y is out`, with what kind of release it is) and gives a very
  concise extract of its headline features, one line each, with an emoji. Its media are pictures only (up to
  four), and it has no link.
- **More replies with pictures** when the release has more features than one post holds: a few lines each, on
  features that go together, with their pictures. A table of numbers (a benchmark) is a picture too.
- **Last reply:** the link to the release notes (`https://github.com/CodeAlta/CodeAlta/releases/tag/X.Y.Z`, which
  shows the card of the release, so no picture), and thanks for the feedback and to the contributors.
- Number the posts `1/N` at the end of each. A post holds 280 characters at most, the numbering included; a link
  counts for 23.
- Pictures are the ones of the tour (`site/img/alta-desktop-*.webp`): the ones that show a feature best. X takes
  WebP, PNG, JPEG and GIF up to 5 MB, four per post, or one video.
- The tone of the owner, as in the thread of 3.0.0:

  ```text
  CodeAlta 3.0 is out, a major release! 🎉
  - Workflows & Code Mode: your agent writes a small script that plans, runs sub-agents in parallel and comes back with a nice markdown with pictures 🧩
  - Watch the graph run live, save it as a workflow 🔁
  1/4
  ```

  ```text
  - New Codex CLI provider (like we do with Claude Code CLI), so ChatGPT Business subscriptions work with CodeAlta 🤖
  - Plugin hooks on every tool call 🪝
  - Sessions resume by themselves when your limit resets ⏰
  - Attach files and answer your agents from your phone 📱
  3/4
  ```

  ```text
  Full release notes https://github.com/CodeAlta/CodeAlta/releases/tag/3.0.0

  Thanks again to all the contributors for your feedback and PRs. Keep it up! 🤗
  4/4
  ```

### No approval to wait for

The owner's request for the release covers the announcement: do not stop for his approval of the thread. Write
it in `tmp/release-X.Y.Z/x-thread.md` (the text of each post, exactly as it will be sent, and the paths of its
pictures) while the packages are published, check each post against the 280 characters, then post it. A post
that went wrong is deleted by the owner.

### Posting

1. `alta mcp activate xapi`: its tools are there in the next step. `get_users_me` must answer `codealta`.
2. Upload each picture with the `xurl` bridge, from the shell (the `chat_media_*` tools of `xapi` are for XChat,
   not for posts):

   ```sh
   npx -y @xdevplatform/xurl media upload --app codealta site/img/<picture>.webp
   ```

   It waits for the processing and prints the media id.
3. Post the first one with `create_posts`:
   `{ "text": "...", "media": { "media_ids": ["<id>", "<id>"] } }`.
4. Post each reply in answer to the **previous** post, so the thread reads in order:
   `{ "text": "...", "media": { "media_ids": [...] }, "reply": { "in_reply_to_tweet_id": "<id of the previous post>" } }`.
5. The result of each has `data.id`: the post is at `https://x.com/codealta/status/<id>`. `get_posts_by_id` reads it
   back. Open the thread and check its text and pictures.

When a post fails in the middle of the thread, fix the cause and go on from the last post that went out: never
post the thread again from the start. A post that went out wrong: say which one in the report, with its link, for
the owner to delete; do not post a correction.

**Errors**

- `402 credits depleted`: the X developer account is out of API credits. Ask the owner to add some.
- `401`: the sign-in has expired. Ask the owner to run `npx -y @xdevplatform/xurl auth oauth2 --app codealta`.
- `403`: the X app lacks "Read and write" permission.
- `xurl binary not found`: npx installed a fresh copy without its `xurl.exe`. Ask the owner to reinstall xurl.

## 14. Report

Tell the owner, with links: the release, the CI runs, the website run, the packages and their versions, the
issues closed, the posts on X, what was skipped and why, and what he has to do himself (the Social preview of the
repository when the banner changed).
