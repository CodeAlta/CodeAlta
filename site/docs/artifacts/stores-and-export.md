---
title: Stores and export
---

# Stores and export

An artifact leaves your computer in one of three ways: as a file in a format anybody opens, as one zip that another CodeAlta installs, or in a store, where it is kept as one file for the people you share it with, with its older revisions where the store keeps them. In each case CodeAlta first [looks for secrets](#the-secret-check) in what leaves.

## Export a file

In CodeAlta Desktop, choose **Export the artifact** in the bar of its tab, then a **Format** and **Export…**, which asks where the file goes.

| Format | What it is |
| --- | --- |
| CodeAlta artifact (`.alta-artifact.zip`) | The artifact as it is, for another CodeAlta: `alta artifact unpack` installs it as a [copy from outside](readme.md#copies-from-outside). |
| Single HTML file | The page in one file that opens in any web browser, without a network: its styles, scripts and images are written into it. |
| Word document (`.docx`) | Reflowable headings, text, lists, tables, links and images for Page artifacts; browser-measured landscape editable slides (1 slide per page with native text, tables, charts, and pictures) for Slides and fixed-canvas types. |
| PowerPoint deck (`.pptx`) | Native editable slides with measured typography, shapes, tables, charts, click builds, and Morph transitions (for Slides, Page, and custom `IArtifactDocumentSource` types). |
| PDF document (`.pdf`) | Vector PDF printed cleanly by a local Chromium browser (matching 16:9 slide geometry for Slides). |
| PNG image | A picture of the whole page. |

PowerPoint, PDF, PNG, and browser-measured Word exports use a local Chromium browser (Edge or Chrome) when available; PowerPoint and Word also support a pure-C# fallback. Slides adds offline HTML (`html`), offline web bundle (`slides-web-zip`), and speaker notes (`notes`), and any plugin can add formats or implement `IArtifactDocumentSource` to plug directly into the shared `docx`/`pptx`/`pdf` engine.

The zip is the one format that carries the artifact whole, with its files and the libraries it uses; the others are what the page shows. Markdown pages export to Word, PDF, PowerPoint, and zip. A script that the page imports as a module from another file is not written into the single HTML file, and is listed as lost.

After an export, **What this format did not keep** lists what the file lost, such as a chart a script draws in a Word document.

**With its comments** adds the review of the artifact to the zip. Without it, the comments stay with you.

An agent exports with `alta artifact export <ref> --format <id> --out <file>`, and packs the zip with `alta artifact pack <ref> --out <file>`; `alta artifact types` lists the formats of each type.

## The secret check

Before a file is written or an artifact is sent to a store, CodeAlta scans the bytes that leave for the [secrets of this computer](../secrets/readme.md) and for what has the shape of a key or of a token.

When it finds one, nothing is written. The answer says where each one is, never what it is; a command lists the first 100. Remove them from the artifact and export again.

In the tab, **Let them leave…** lets these findings leave, 500 at most, after your computer asked you to confirm that it is you. A command never can: `alta artifact pack`, `export` and `push` stop with `artifact.secretsDetected`, so an agent cannot let a secret out.

While the secrets of the computer cannot be read, for example with a locked key store, nothing leaves.

## Stores

A store keeps an artifact as one file where you already keep and share files. CodeAlta has no storage of its own and reaches only the places you connect.

| Store | Where the artifacts are |
| --- | --- |
| **Zip files** (`zip`) | `<name>.alta-artifact.zip` files in a folder of this computer. A folder that a drive keeps in sync is a simple way to share. |
| **Folder** (`folder`) | Folders in a folder of this computer. |
| **Microsoft 365** (`microsoft-365`) | The folder `Apps/CodeAlta` of your OneDrive, personal or of a work account. CodeAlta asks for that folder and for nothing else of your files. |
| **Google Drive** (`google-drive`) | The files CodeAlta created in your drive, and the folders and files you give it in the Picker of Google. It sees nothing else of your drive. |

### Connect a store

In CodeAlta Desktop, open **Artifacts** in the rail and go to **Stores**.

- For a store of this computer, choose **Connect a folder…** and choose the folder in the dialog of your system.
- For a drive, choose **Sign in**. You sign in and, for Google Drive, choose a folder in your web browser while CodeAlta waits. **Connect a place** adds another folder of Google Drive later; Microsoft 365 has one place, the folder of CodeAlta.
- The button beside a place forgets it. Nothing in the place is removed. The place a drive has of itself (the top of your Google Drive, the folder of CodeAlta in OneDrive) stays until you sign out.
- **Sign out** signs you out of a drive on this computer and forgets its places.

Only you connect a place or sign in: an agent that runs `alta artifact store connect` is refused. From a terminal, `alta artifact stores` lists the stores and their places, and `alta artifact store connect|disconnect|signout` change them.

A build of CodeAlta that is not registered at Google or at Microsoft says so in the list and cannot use that drive.

### Push, pull and revisions

In CodeAlta Desktop, **Export the artifact** in the bar of the tab also lists the places you connected, each with the account its store is signed in as: choose one, then **Keep in the store**. The place is the one of that account: when somebody signs in to the store as another account before the artifact is written, nothing is written and you choose again. For an artifact a store keeps already, the first choice writes a new revision where it is, and **Revisions in…** lists the revisions the store keeps. For an artifact of a project that is in no store, **History in git** lists the commits that changed its folder.

You can also ask a session to keep an artifact in a store, or run the commands yourself:

| Command | What it does |
| --- | --- |
| `alta artifact push <ref> --store <id> [--location <place>]` | Writes the artifact in the store, after the secret check. Later, `alta artifact push <ref>` writes a new revision of it there. |
| `alta artifact store list <store>` | Lists the artifacts of the connected places. `ref` of each is what `pull` takes. |
| `alta artifact list --store <id>` | Lists the artifacts of your projects that the store keeps. `--origin outside` lists the copies that came from outside, and `--space <name>` the artifacts of the projects of a space. |
| `alta artifact store pick <store>` | Lets you give the store one artifact somebody shared with you, in the store's own way. Only you do. |
| `alta artifact pull <store>:<reference>` | Installs the artifact as a copy from outside, in the project or with `--global` for you alone. |
| `alta artifact revisions <ref>` | Lists the revisions the store keeps: a drive keeps the older ones, a folder of zips only the current one. The older revisions of a folder are the commits of git that changed it, also for an artifact of a project that is in no store. |
| `alta artifact link <ref>` | Gives the address where a person who has access opens the artifact in the store. It changes no access. |

Each write names the revision it started from, so that what somebody else saved meanwhile is not lost:

- Every store compares the revision before it writes. A write that started from an older one is refused (`artifact.conflict`) and nothing is written: pull that revision, bring the changes together, then push with `--base-revision`.
- **Google Drive** cannot compare and write in one step. CodeAlta compares, writes, then reads the history of the file. When somebody saved between the two, the push succeeds and says so (`conflict`, with the revision of the other writer): the drive keeps both revisions, and you bring them together.

> [!WARNING]
> Two writes at the same moment can both pass the comparison: in Microsoft 365 while the last part of an upload travels, and in a folder of this computer that two computers write through a synced folder, which get what the drive makes of it.

When a drive took a write and its answer was lost, CodeAlta asks the drive for the file. A file that holds what was written is that write, and the push ends as usual. A file that holds something else was written by somebody right after: the push says so and records no revision, and the next push stops with the revision the store has now, to look at before you push with `--base-revision`. When the drive does not tell which file was written, the push fails and nothing is recorded: `alta artifact store list` shows what the store has.

Where an artifact is kept is recorded for you on this computer, not in the artifact: a copy you give away says nothing of your drive.

## CodeAlta TUI and the command line

CodeAlta TUI and `altacli` export and use stores with the same commands. A drive is signed in to from CodeAlta Desktop or with `alta artifact store connect <store>` in a terminal of the computer, which opens the web browser.
