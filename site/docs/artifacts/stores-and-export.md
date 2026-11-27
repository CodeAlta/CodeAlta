---
title: Stores and export
---

# Stores and export

An artifact leaves your computer in one of three ways: as a file in a format anybody opens, as one zip that another CodeAlta installs, or in a store, where it is kept with its revisions for the people you share it with. In each case CodeAlta first [looks for secrets](#the-secret-check) in what leaves.

## Export a file

In CodeAlta Desktop, choose **Export the artifact** in the bar of its tab, then a **Format** and **Export…**, which asks where the file goes.

| Format | What it is |
| --- | --- |
| Artifact (`.alta-artifact.zip`) | The artifact as it is, for another CodeAlta: `alta artifact unpack` installs it as a [copy from outside](readme.md#copies-from-outside). |
| Single HTML file | The page in one file that opens in any web browser, without a network: its styles, scripts and images are written into it. |
| Word document | The headings, text, lists, tables, links and images of the page. What a script draws and a layout made with CSS are not kept. |
| PDF document | The page as a web browser prints it. |
| PNG image | A picture of the whole page. |

PDF and PNG need a Chromium browser on the computer (Edge, Chrome). A plugin can add formats.

After an export, **What this format did not keep** lists what the file lost, such as a chart a script draws in a Word document.

**With its comments** adds the review of the artifact to the zip. Without it, the comments stay with you.

An agent exports with `alta artifact export <ref> --format <id> --out <file>`, and packs the zip with `alta artifact pack <ref> --out <file>`; `alta artifact types` lists the formats of each type.

## The secret check

Before a file is written or an artifact is sent to a store, CodeAlta scans the bytes that leave for the [secrets of this computer](../secrets/readme.md) and for what has the shape of a key or of a token.

When it finds one, nothing is written. The answer says where each one is, never what it is. Remove them from the artifact and export again.

In the tab, **Let them leave…** lets these findings leave after your computer asked you to confirm that it is you. A command never can: `alta artifact pack`, `export` and `push` stop with `artifact.secretsDetected`, so an agent cannot let a secret out.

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

- For a store of this computer, choose **Connect a folder** and give the full path of the folder.
- For a drive, choose **Sign in**. You sign in and, for Google Drive, choose a folder in your web browser while CodeAlta waits. **Connect a place** adds another folder later.
- The button beside a place forgets it. Nothing in the place is removed.
- **Sign out** signs you out of a drive on this computer and forgets its places.

Only you connect a place or sign in: an agent that runs `alta artifact store connect` is refused. From a terminal, `alta artifact stores` lists the stores and their places, and `alta artifact store connect|disconnect|signout` change them.

A build of CodeAlta that is not registered at Google or at Microsoft says so in the list and cannot use that drive.

### Push, pull and revisions

Ask a session to keep an artifact in a store, or run the commands yourself:

| Command | What it does |
| --- | --- |
| `alta artifact push <ref> --store <id> [--location <place>]` | Writes the artifact in the store, after the secret check. Later, `alta artifact push <ref>` writes a new revision of it there. |
| `alta artifact store list <store>` | Lists the artifacts of the connected places. `ref` of each is what `pull` takes. |
| `alta artifact store pick <store>` | Lets you give the store one artifact somebody shared with you, in the store's own way. Only you do. |
| `alta artifact pull <store>:<reference>` | Installs the artifact as a copy from outside, in the project or with `--global` for you alone. |
| `alta artifact revisions <ref>` | Lists the revisions the store keeps. |
| `alta artifact link <ref>` | Gives the address where a person who has access opens the artifact in the store. It changes no access. |

Each write names the revision it started from. When somebody else saved a newer one, the store refuses the write (`artifact.conflict`) and nothing is overwritten: pull that revision, bring the changes together, then push with `--base-revision`. A folder of zips compares revisions within one CodeAlta only: two computers that write the same zip through a synced folder get what the drive makes of it.

Where an artifact is kept is recorded for you on this computer, not in the artifact: a copy you give away says nothing of your drive.

## CodeAlta TUI and the command line

CodeAlta TUI and `altacli` export and use stores with the same commands. A drive is signed in to from CodeAlta Desktop or with `alta artifact store connect <store>` in a terminal of the computer, which opens the web browser.
