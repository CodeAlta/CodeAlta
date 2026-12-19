---
title: Artifacts
---

# Artifacts

An artifact is a page an agent writes for you to read, review and share: a report, a comparison, a dashboard, a small interactive tool. It is a folder of your project, by default `artifacts/<name>/`, with plain HTML, CSS and JavaScript, or Markdown. Nothing is compiled, so what you review in **Changes** and commit is what is shown.

CodeAlta shows the page in a tab, apart from your code. The page reaches the network only at the web addresses its manifest names, and none by default. You comment it where it is wrong, and the agent answers each comment. To give it to somebody else, [export it or keep it in a drive](stores-and-export.md).

CodeAlta ships with three built-in artifact types: **Page** (HTML/CSS/JS or Markdown), **[Slides](slides.md)** (Markdown-first 16:9 presentation decks with live Present mode, Speaker View, LaTeX, Mermaid, syntax highlighting, and editable PowerPoint/Word/PDF export), and **[Design System](design-systems.md)** (W3C DTCG tokens, multi-page spatial artboards, live contrast audit, and reusable themes you can optionally bind to pages and slides). A plugin can add further types beside them: see [Writing artifacts](developers.md).

## Create an artifact

In CodeAlta Desktop:

- Ask a session for it, for example "make a page that compares the three options". The agent uses the skill `artifact-page`, creates the folder, declares it in the [project map](../monorepos.md) and opens it in a tab.
- In the prompt of a session, type `/page`, the command of the type, and say what the page is about. **New artifact**, in the bar of the composer, lists the types and writes the call for you; for a type without a skill, it writes the name of the type.
- Open **Artifacts** in the rail, or run `/artifacts`. A card per type starts a new artifact: give it a title, check its name and its project, and choose **Create**. The empty page opens in a tab; ask a session of the project to fill it.

The catalog also lists the artifacts of a project, or of all of them. Find one by its words, narrow the list by type, by where it came from (a project, or outside), by the store that keeps it and by space, and select a row to open it.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-artifacts-catalog.webp" alt="The Artifacts tab of CodeAlta Desktop with the Page, Design System and Slides cards for making a new artifact, above thumbnails of two pages, two slide decks and a design system" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Artifacts tab: a card per type to make a new artifact, then the artifacts of every project.</figcaption>
</figure>

In the Explorer, an artifact is listed under its project like any [sub-project](../monorepos.md), with its sessions, and drawn with the icon and the color of its card, or of its type. The button on its row shows its page. Selecting the artifact, or opening one of its sessions, shows the page beside the prompt or the session, unless a tab already shows it; the artifact button above the prompt shows it again.

## Read it in its tab

The tab follows the files of the artifact: an edit by the agent shows within a few seconds. When an edit breaks the page, the page before stays in front and a strip says so; **Show the new page** shows what is broken, and the session beside the tab is told the problems the page reported.

The bar of the tab has:

- The state of the artifact: **Of the project**, or for a [copy from outside](#copies-from-outside) **Trusted**, **Not trusted** or **Its code cannot run**.
- **Reload the artifact**, and the count of the problems of the page when it has some.
- **Size of the page**: the width of the tab, or a desktop (1280), a tablet (768) or a phone (390), and a zoom from 50 % to 200 %.
- **Comment this artifact**, **Tweaks**, and **Editor** for a type whose plugin brings one.
- **Export the artifact** and **Open in the browser**, which shows the page in your web browser.
- **More actions** (`⋯`) with **Rename…**, **Refresh preview banner**, and **Delete…**.

Opening an artifact keeps its existing preview. To replace `card/banner.jpg`, choose **Refresh preview banner** in the tab or from the `⋯` menu on its card or row in **Artifacts**. This command is not available for copies from outside or artifacts with a custom banner. If CodeAlta cannot find Chromium, open the artifact and run the command in its tab with the page or first artboard in view. For slides, show the first slide in **Focus**.

A session that is open beside the tab knows which artifact and which document you look at, the element you selected and the problems of the page, so "fix this" needs no path.

## Comment it

Choose **Comment this artifact** to open the comments beside the page. While they are open, the page marks the elements and the areas that open comments are about with a dashed frame and their number.

- **Point at an element**, then click what is wrong in the page and write what should change. Press and drag instead to comment an area of the page. `Esc` leaves the mode. CodeAlta keeps a picture of what you pointed at with your comment: **Picture** shows it on the thread, and the session you send the comment to looks at it.
- **Whole artifact** comments the artifact as a whole.
- Answer a thread, or resolve it when you agree with the result.
- **Send the open comments to this session** gives the open threads to a session of the project.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-artifact-comments.webp" alt="A page artifact open beside its session, with numbered dashed pins on the page, and the comments with a thread the agent answered and marked addressed, an open thread and an area comment with its picture" loading="lazy">
  <figcaption class="small text-secondary mt-2">Comments on a page: the agent answered one thread and marked it addressed; the others wait, one of them with the picture of the area it is about.</figcaption>
</figure>

The agent does what a thread asks, replies with what it did and marks the thread addressed. Only you resolve it. The comments are files of the artifact (`review/`), with their pictures, so the next person and the next session read them too. They leave with an export only when you ask for it: a picture shows what the page showed, and is not searched for secrets.

## Tweaks

A page can declare what its reader may adjust: an accent color, a density, a caption. **Tweaks** shows these controls beside the page, and a value you change applies at once. **Save** writes your values into the artifact; until then they are yours, in this tab. A control marked **from the page, not saved** was declared by the page while it runs: its value is tried in the tab, also when you set it with a control of the page itself, and is never written into the artifact. A page does not change the other values: only you do, here.

## Preview an HTML file

An `.html` file of a project that is no artifact can be shown the same way: choose **Preview in an artifact tab** in the menu of the file, or of its tab in the code editor. The page runs without the network and follows its files. It has no comments, tweaks or export; ask a session to make it an artifact when it deserves them.

## Drafts of a session

An agent can keep an artifact apart, with its session, instead of adding it to the project: a draft, or a page you did not ask to add. It shows in a tab like any other, and it goes when the session does. Ask the agent to keep it (`alta artifact keep`) to move it into the project.

## Copies from outside

An artifact somebody gave you, as a `.alta-artifact.zip` file or from a [store](stores-and-export.md#stores), is installed as a copy: under `.alta/artifacts/<name>/` of a project, which git ignores, or for you alone. In CodeAlta Desktop, **Install a copy…** in the catalog asks for the zip in the file dialog of your system, then for the project. You can also ask a session to install it, or run `alta artifact unpack <zip>`.

A copy is for reading: a session is not given it to change, and you can still comment it. Its page is shown at once, without the network; to work on it, ask for a copy of the project (`alta artifact remix`), with the comments it came with when a session is to answer them (`--with-review`). A copy installed in a project is listed under it in the Explorer; the [Sub-projects window](../monorepos.md#the-sub-projects-window) of the project hides it.

An artifact can carry code that runs on your computer with your rights, and can ask for more than a page gets, such as web addresses its page reaches. For a copy, none of this happens until you decide. The tab lists what the copy waits for, and **Trust this artifact…** asks your computer to confirm that it is you (Touch ID, Windows Hello or your password): an agent cannot answer in your place. The trust covers the code as it is. One changed byte of it ends the trust the next time the code is used, and **Stop trusting** takes it back.

> [!NOTE]
> Where the computer has no such confirmation (Linux, Windows 10), a copy cannot be trusted yet: its page is shown, and its code does not run.

> [!WARNING]
> On Windows, a page can still open a peer connection (WebRTC): the engine of the window (WebView2) has no switch for it, and it is the one way a page has to the network there. On Windows, open only copies from people you trust.

Before you decide, you can ask a model what the code does: `alta artifact analyze <ref> --model <provider>:<model>` sends the text of the artifact to that provider and keeps the answer on this computer, with what you trust. The answer informs you; it never grants the trust.

A copy from outside is not given to a web browser, and its comments are not sent to a session.

## CodeAlta TUI and the command line

CodeAlta TUI and `altacli` have no catalog and no tab. Agents create, check, comment and export artifacts there with the same `alta artifact` commands, and `alta artifact open <ref>` shows the page in the web browser of the computer.
