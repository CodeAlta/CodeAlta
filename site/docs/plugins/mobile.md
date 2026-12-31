---
title: Mobile plugin
---

# Mobile plugin

The built-in Mobile plugin shows the sessions of a computer on a phone. CodeAlta Desktop serves it, and so does [CodeAlta Node](../fleet/machines.md) (`altanode`) on a machine without a window; the command-line application (`altacli`) never does. You follow a session as it runs, read its timeline, answer it, steer a turn that runs, stop it, start a new session, and read and start the [work items](#work-items) of the computer, from the phone. The phone reaches the computer through [Tailscale](https://tailscale.com), on your own tailnet, or through a [Dev Tunnel](#without-tailscale-dev-tunnels) of Microsoft, with nothing to install on the phone.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-mobile.webp" alt="Three phones showing the sessions of CodeAlta live, the timeline of a session with its prompt, and the choice of a model and its reasoning effort" loading="lazy">
  <figcaption class="small text-secondary mt-2">On the phone: the sessions as they run, the timeline of a session, and the model and effort of the next prompt.</figcaption>
</figure>

## What you need

- CodeAlta Desktop on the computer, or CodeAlta Node on a machine (see [On a node](#on-a-node)).
- Tailscale on the computer and on the phone, signed in to the same tailnet. Without Tailscale, see [Dev Tunnels](#without-tailscale-dev-tunnels).
- On the tailnet, **MagicDNS**, **HTTPS certificates** and **Tailscale Serve**. The [DNS page](https://login.tailscale.com/admin/dns) of the Tailscale admin console turns on the first two. The first time the plugin publishes the computer, Tailscale gives a link that turns on Serve: the Mobile tab shows it.

## Turn it on

The plugin is off until you turn it on: it publishes your computer on your tailnet.

1. Open **Settings > Plugins** and turn on **Mobile**.
2. Open the **Mobile** tab with the phone button of the title bar, `Ctrl+G M`, **Mobile: connect a phone** in the search of the window (`Ctrl+P`), or **Open the Mobile tab** in **Settings > Extensions > Mobile**.
3. Scan the QR code with the camera of the phone.

<figure class="alta-figure my-4" style="max-width: 40rem;">
  <img src="{{site.basepath}}/img/alta-desktop-mobile-tab.webp" alt="The Mobile tab of CodeAlta Desktop with the QR code of the phone page and its address on the tailnet, both blurred" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Mobile tab: the QR code to scan and the address of the page on your tailnet (blurred here).</figcaption>
</figure>

The phone opens the page of the sessions and stays signed in. Add it to the home screen to open it as an app.

When something keeps a phone from connecting, the Mobile tab says what it is and how to fix it: Tailscale is not installed, not signed in, Serve is not enabled on the tailnet, or the port is used by something else. **Try again** asks Tailscale again once it is fixed. If you install Tailscale while CodeAlta is open, choose **Try again** without restarting CodeAlta.

## Notifications

In the installed app, tap **⋯** at the top, then **Notifications**, and allow them. CodeAlta notifies you when a turn completes or fails (except a sub-agent's, which reports to its parent), or a session needs your answer, review or permission, even while the app is in the background. Tap a notification to open that session. Tap **Notifications** again to turn them off. If you blocked them, allow notifications in the app's settings on your phone first. Notifications require a browser with Web Push support; on iPhone and iPad, open CodeAlta from the home screen.

The computer must stay on with CodeAlta Desktop and the Mobile plugin running, and be able to reach your browser's push service. Notification delivery follows your phone's notification and Focus settings. Push messages are encrypted and contain only a session identifier and the kind of notification, not your conversation or commands. **Reset access** also stops future notifications to disconnected phones.

## On the phone

- **The top bar**: on the list, **＋** for a new session, the magnifier, the filter, **Refresh** and **⋯**, whose menu holds the text size (**A−**, **A+**), the theme (**Auto**, **Light**, **Dark**) and, where the phone offers them, **Notifications** and **Install the app**. On a session: Back, the dot that says whether the phone is connected, the title (tap it to read it whole, tap again to shorten it), the magnifier and **⋯**, whose menu also holds **New session**, **Refresh** and **Archive the session**. A tap outside the menu or Back closes it.
- **The sessions** appear six at a time, latest activity first. Each has a dot and a line that show what it does, such as working, calling tools, thinking or writing.
- **Filter by project or label** with the funnel in the top bar. Check a [label](../labels.md) to select its projects, including those under its sub-labels. Uncheck individual projects to leave them out. Type to find a label, project, folder or machine. **Select all** and **Clear** affect only the matches while you search. Tap **Done** to apply the selection. To see everything again, empty the search and tap **Clear**, then **Done**. The phone remembers the checked projects separately for **All machines** and each machine.
- **Search**: the magnifier of the list searches the sessions of this computer in the spaces available to the phone and the projects selected in the list. From two characters on, the results take the place of the list. **Sessions** matches every word across the title, project or id, best match first. **Conversations** searches prompts and answers by whole words and the start of the last word. Tap a result to open its message with **Find**; use **Search older messages** if it is farther back than the pages loaded automatically. **Archived** opens matching archived sessions to read, with **Restore** in place of the prompt. When the search index is off, **Sessions** and **Archived** still work. Back from a result returns to its tab; **×** or Back closes search and brings back the list.
- **The order stays still while you look at it.** A card changes in place as its session works; the cards slide to their new places a few seconds after the list was last touched or scrolled, never under your finger. Coming back to the list, or **Refresh**, puts them in order at once.
- **Sub-agents**, the sessions a session started, are folded under it: a row at the bottom of its card says how many there are and what they do, such as `3 sub-agents · 1 waits for you · 1 running`. Tap it to show them under the card, joined to it by a line, or to fold them again; the phone remembers it. A sub-agent that waits for your answer opens the fold by itself. A sub-agent whose session is not in the list shows on its own, with **Sub-agent of** and the title of that session.
- **A session**: its timeline, with the messages, the thoughts, the tool calls and the diagrams. A tool call shows what it works on, such as its command or its file, also on the line of the work while it runs. Tap a call to read it: the folder it works in, its command or arguments, the files it changed, its exit code, its diff and a few lines of its output: the last ones for a command, the first ones otherwise. Tap those lines to read the output full screen, a page at a time; **×** or Back closes it. The copy icon at the end of a line copies that value whole: a path, a folder, a command, or all of the output, up to 1,000,000 characters. A session opens on the latest messages, and older ones load as you scroll up. Each message shows the time it was written, and a line marks each day. A diagram opens in a tab of its own, where you can zoom. Wide tables scroll sideways.
- **A file a message links**: tap a link in an answer or in a prompt you sent to read the file full screen, a page at a time. A link to a line or a range of lines opens the file around it, with those lines highlighted. A Markdown file is drawn as Markdown, unless the link names a line; the eye and code buttons of its bar switch between the drawn file and its text, at the same place. **×** or Back closes it. A file that isn't text, a folder and a file over 16 MB aren't shown.
- **A session a message links**: a link to a session is a chip with its state and its project; tap it to open that session.
- **Find**: the magnifier at the top of a session searches the messages. In **Aa**, turn on **Search in reasoning and tool calls** to include thoughts and tool calls, but not their output. Folded work that holds the text opens while you look and folds again after. The bar takes the top of the screen, and the prompt comes back when it closes. The count says which match shows, such as `3 of 12`, with a `+` while older messages aren't loaded: **Search older messages** loads them and searches them too. The arrows go to the previous and next match, and the keyboard's Search key goes to the nearest one. **Aa** also holds **Match case**, **Match whole word** and **Use regular expression**. **×** or Back closes the bar. The magnifier of a file or an output shown full screen finds in it the same way; **Search the whole file** reads the rest of a long file first, up to 1,000,000 characters.
- **What CodeAlta sent**, not you, shows as a card of one line that opens on a tap: the end of a **background job** (its title or command, and a chip with how it ended and how long it ran; its command and output open with a copy button), a **message of another agent** (the session that sent it, which a tap opens), a reminder, a review round, a model fallback or an automation. The result of a workflow that ended in the background shows open, with what the script presented to you, how it ended, and what it returned folded under **Result**.
- **Images**: the photos of a prompt, the images a tool gave the model (under the line of its work) and the pictures an answer shows. A tap shows one full screen: pinch to zoom, swipe sideways to the next one, swipe down or tap **×** to close.
- **Workflows** ([Code Mode](../sessions/code-mode.md) scripts): a card on the work of the turn with the title of the script, its state, how many steps are done and the step it is at (or, for a script without steps, the call it makes), or that it waits for your answer. What the script presents to you shows on it whole, as it goes. A script with steps, sessions or something it presented keeps its card under the line of the work; a script that only made calls folds with the work once it ended, and its card is in the place of its call when you open the work. A tap lists its steps with their times, the sessions it started, which open on a tap, and the calls it made, such as the files it read. A question of the script is answered in its ask card.
- **Questions and review requests** of agents, as in the window. A session that waits for you shows **Waits for your answer** in the list. On its page, once its turn has ended, the ask takes the place of the prompt; a question of a script shows at once, while its turn runs. Pick a choice or write an answer for each question, then **Submit**. For a review request, read its message, choose **Approve**, **Request changes** or **Comment**, add an overall comment if you like, then **Submit review**. A review of a file, such as a plan, shows the file above that card. The card folds to a thin bar as you scroll the file or tap its text, and comes back when you reach the end or tap the bar, whose **Review** button counts the questions that wait. While you type, the card has the height it needs above the keyboard, and the file shows in what is left. To read the conversation or talk to the agent before you decide, choose **Conversation**: the card becomes a bar above the prompt, the review waits with what you wrote, and **Plan** (or **File**) brings it back; submit it once the agent stops. Comments on lines are written on the computer, and those already written go with the review. **Cancel** leaves without answering, after asking first.
- **Permission requests** of agents, as in the window. A session that waits shows **Waits for your approval** in the list. On its page, a card above the prompt shows the command and its folder, the files of a change and the folder that holds them, or the skill to load, with what the agent says of it. **Allow once** or **Deny** answers it. A request to delete archived sessions lists them, and **Delete** or **Deny** answers it. A denial does not stop the agent: use **Stop**, which stays below the card. The choices stay off for a moment when a request shows, so that a tap meant for the one before does not answer it. **Allow this skill**, which allows a skill for good, is only on the computer. When CodeAlta cannot tell whether the session got your answer, the card says to check the session on the computer. Only a phone you connected can answer, but anyone holding it can allow what agents ask: keep it locked, and use **Reset access** (below) if you lose it.
- **A run of an automation that waits for you** ([autonomy](../automations.md#decide-what-it-does-without-you)) says so under its request, with **Take over**: the run is yours, nothing stops it while you decide, and you answer its requests as any other.
- **Runs that wait for you** are also listed above the sessions, with **Take over**: those of this computer, and those of the machines of your server that it told you of, such as a run of your team. Your computer signs the take-over for you, and the machine checks that you answer the approvals of its automation.
- **While an answer goes**, the card says so. When the session does not take it, the ask comes back with what you wrote, to send again. When CodeAlta cannot tell whether the session got it, the card says to check the session on the computer.
- **The prompt** sends to an idle session. While a turn runs, **Steer** sends into that turn, **Queue** keeps the prompt until the turn ends, and **Stop** stops the turn.
- **The suggested next prompt** ([prompt suggestions](../sessions/readme.md#prompt-suggestions)) shows as a chip above the empty prompt, such as `↳ go ahead`. Tap it to put it in the prompt, to change or send. It goes while you type, while a turn runs, and while a request or a question waits for you.
- **A prompt that waits** has two buttons while it can be taken back: the trash deletes it, and the pencil puts its text back in the prompt to change it (it then goes to the end of the queue when you queue it again). A steered prompt can be taken back until the agent receives it, usually at its next step; after that the card says it is too late. A queued prompt is still listed when the page reloads; a steered one is not, and neither is a prompt queued in the window of CodeAlta Desktop. A prompt with files can be deleted, not edited. A next step that an agent queued shows as the **Agent message** it becomes, marked **queued**, with the session that queued it: it can be deleted, not edited.
- **Background jobs** keep their count above the prompt even after the agent's turn ends. Tap **N in the background** for **Running** and **Recent** jobs with their duration and outcome, then tap a job for its command and live output. **Stop job** stops that command. Ended jobs stay listed for ten minutes, with **N ended** above the prompt; their results also appear in the conversation.
- **Files and photos** go with the prompt, from the paperclip beside the prompt buttons (and beside **Start** for a new session): 64 at most, 20 MB each and 64 MB in all. A photo is scaled down to 2048 pixels on its longest side. Images need a model that reads them. In a session on this computer, while a turn runs, **Queue** takes the files with the prompt; **Steer** sends the text alone, and the files wait for the next **Send** or **Queue**.
- **The model chip**, beside the prompt buttons, shows the session's model and effort, such as `GPT-6.1 Sol · low`. Tap it to choose another model of the provider and its effort. **⋯** holds the agent prompt, the provider, the permissions (when the provider has modes) and **Queue rather than steer while it works**, which makes Queue the first button during a turn. A choice shows in blue until the next prompt takes it, and the session keeps it. A steered prompt changes none of these. The provider changes at once, as on the computer: the session keeps its history, and its next prompt runs with the default model of the new provider. It changes only while the session is idle and no prompt waits in its queue.
- **A new session**: the project and the prompt, then the model chip beside **Start** to choose a model and effort or one of the [tiers](../model-tiers.md) of the destination space, including its custom tiers. **None (Chat)**, first in the list of projects, starts a chat on the computer, in no project. The project defaults to that of the session you are viewing; from the list, to the last project used, or to the first project the list keeps to when that one is not among them. **⋯** holds the agent prompt, the provider, the permissions and a worktree of its own (not for a chat). The choices are remembered for each project.
- **Archive** a session by swiping it to the right, or with **Archive the session** in the **⋯** menu of its page. If it has child sessions, choose whether to archive them too; **Yes** is selected by default. **Restore** brings back the sessions just archived.
- **Rename the session** and **Delete the session** are in the **⋯** menu of its page, beside **Archive the session**, for the sessions of this computer. Restore an archived session before renaming or deleting it. A new title stays until someone changes it. **Delete** asks first, then permanently removes the session history and that of its child sessions; it does not delete the project. The phone refuses the whole deletion if any session is at work, outside the Mobile plugin's assigned spaces or on another machine.

<figure class="alta-figure my-4" style="max-width: 48rem;">
  <img src="{{site.basepath}}/img/alta-desktop-mobile-approval.webp" alt="Two phones: the session list with a session that Waits for your approval, and the page of that session with the card Allow this command? for git push, Deny and Allow once, and Stop below" loading="lazy">
  <figcaption class="small text-secondary mt-2">A permission request on the phone: in the list, then on the page of its session.</figcaption>
</figure>

<figure class="alta-figure my-4" style="max-width: 48rem;">
  <img src="{{site.basepath}}/img/alta-desktop-mobile-jobs.webp" alt="Three phones: 2 in the background above the prompt, the list of background tasks with Running and Recent, and the output of a job with Stop job" loading="lazy">
  <figcaption class="small text-secondary mt-2">The background jobs of a session: their count above the prompt, the list, and the output of one.</figcaption>
</figure>

## Work items

**Work items**, above the sessions of this computer, opens the [tasks and plans](../work-items.md) of its projects.

- **The list** shows the four stages with their counts at the top — **Inbox** (what waits for your decision), **In progress**, **Backlog** and **Closed** (done plans, and the done or dismissed tasks whose files are kept) — and remembers the stage you last chose. Each stage lists its newest items first. A card shows the title, the day the item was created, what it is (**Plan**, or **Gap**, **Problem** or **Improvement** for a task), the short id of a task, its project, its tags and its summary. A plan in the inbox also says **Draft**, **Ready** or **Blocked**, and a closed item says **Done** or **Dismissed**. The filter button keeps the list to the projects checked for the sessions.
- **An item** opens on a tap: its status, its text, and the session that does it, which a tap opens.
- **A task a message names** by its short id or its id, in code, such as `p53b`, is a chip in the colour of what the task is; tap it to open the task. A link to the file of a task or a plan in the project folder (`.alta/tasks/…md`, or a plan in the project's [plans folder](../work-items.md#files), `.alta/plans/…md` by default) opens the item too; the same file in a worktree or in another project opens as [a file](#on-the-phone). Back returns to the session.
- **Start** opens the new-session form with the item in place of the prompt, in the project of the item: choose a tier or a model and its effort, and in **⋯** the agent prompt, the provider, the permissions and a worktree of its own, then **Start**. The session gets the prompt a start from the Work items tab sends, takes the title of the item, and opens. The item is then **In progress**.
- **The other buttons** are those of the Work items tab. For a task: **Backlog**, **Back to Inbox**, **Mark done** and **Dismiss**. For a plan: **Mark ready**, **Mark done**, and **Reopen** once it is done. **Mark done** and **Dismiss** ask again in the button before they act, since the [settings](../work-items.md#files) may delete the file of the item.

Creating a task, its tags, the review of a plan, removing an item and **Do it in this session** are on the computer. The page of [a node](#on-a-node) has no work items.

## On a node

A machine that runs [CodeAlta Node](../fleet/machines.md) serves its own sessions to a phone, with no window and no screen: an always-on Mac mini, a Linux server. The node needs the .NET 10 ASP.NET Core runtime beside .NET (the .NET SDK has both), and the page stays off until you turn it on.

```console
$ altanode mobile on
```

It prints the address of the page and a QR code in the terminal; scan it with the phone. **The code connects one phone and lasts five minutes**: scan it, or run `altanode mobile` for a new one. A phone that is connected stays connected.

| Command | What it does |
| --- | --- |
| `altanode mobile` | Where the page is served, a new QR code, or what keeps phones out and how to fix it |
| `altanode mobile on` and `off` | Turns the page on or off; the phones keep their access for the next time |
| `altanode mobile set [--network tailscale\|devtunnel] [--port n] [--https-port n]` | The settings of **Settings > Extensions > Mobile** |
| `altanode mobile reset` | **Reset access**: disconnects every phone |

The commands go through the node's local control, so they need the node running and listening. A computer that manages the node ([Manage a machine from CodeAlta Desktop](../fleet/machines.md#manage-a-machine-from-codealta-desktop)) shows **Connect a phone** on the page of the machine, with the same QR code and settings.

What a node's page does:

- It shows the sessions of that machine only, the way a desktop shows its own, and it **answers permission requests**. The agents of a node cannot ask questions or request reviews, so the page has none of them. It has no [work items](#work-items) either: a task named in a message stays plain code.
- A session the phone starts or prompts is run as the work of a paired computer is: under the policy of the machine, in a worktree of its own, within its budgets and seats. Files and photos can total up to 16 MB per prompt.
- **A node that other people use does not serve the page.** A phone has the access of the owner of the machine, with no person attached: a node that lets other people in (a team machine, a person it invited) refuses to turn it on, and stops serving when it becomes one.
- It reaches phones through Tailscale or a Dev Tunnel, as a desktop does; when something keeps phones out, `altanode mobile` says what and how to fix it.

## Other machines

A desktop can show on the phone the machines it reaches: the ones it is paired with, and the ones of its [server](../fleet/server.md), directly or relayed. It is off until you turn it on, since a lost phone then reaches more than this computer: phones connected before only reach this computer.

1. Open the **Mobile** tab, or **Settings > Extensions > Mobile**.
2. Turn on **Show my other machines on the phone**. The switch is there only when this computer reaches other machines.

The line that names the computer at the top of the phone page becomes a chip that opens **Machines**: **All machines**, this computer, and each machine with its state (online, offline with when it was last seen, **Not allowed**), whether it is reached **direct** or **relayed**, and how many of its sessions wait for you. **All machines** lists the sessions of every machine, latest activity first, with the machine on the cards of the others. **Run on** in a new session chooses the machine; its projects, agent prompts, providers, models and efforts are the ones of that machine.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-mobile-machines.webp" alt="Three phones showing the sessions of every machine with the machine on their cards, the Machines sheet with the state of each machine, and a session of another machine" loading="lazy">
  <figcaption class="small text-secondary mt-2">The sessions of every machine, the <strong>Machines</strong> sheet, and a session of another machine.</figcaption>
</figure>

A session of another machine has the same page, with its machine in the header. The phone does what your computer may do there: **view** reads, **drive** prompts, steers, stops, answers and changes the provider, archives and stops jobs, **start** begins a session. A machine that gives this computer **view** only is read-only on the phone.

- **Offered**: the list, the timeline, the output of tool calls, images of a session, background jobs, notifications, permission requests and questions, and the prompt with its model and effort.
- **Files and photos**: the paperclip appears when the machine accepts [attachments](../fleet/sessions.md#see-and-drive-its-sessions). On another machine **Steer** sends them with your text, too.
- **Not offered, and not shown**: review requests (the session says **Review it on a computer**), files and pictures of the disk that a message links, the choice of a worktree for a new session, and the [work items](#work-items) of the machine: the phone lists and starts those of this computer only, and a task named in a session of another machine stays plain code. A machine whose CodeAlta is too old says **Update CodeAlta on this machine**.
- **An offline machine** keeps its last list of sessions, read-only. A machine that no longer lets this computer in shows **Not allowed**, with no sessions.
- **A session this computer moved** to another machine says where it went and opens it there.
- **A machine of a team**, where you are one person among others, lists and drives your sessions; a new session is started there from a computer, since the phone cannot read its projects and models.
- **Machines are not transitive.** The phone sees the machines this computer reaches, never the machines they reach, and a node shows its own sessions only.

Turning the setting off, **Reset access**, or a change of the [spaces](#spaces) ends what the phone follows of the other machines at once: its streams close and the notifications that wait are dropped.

## Other private networks

A plugin can bring another VPN or tunnel (see [A private network](developers.md#a-private-network)): it is offered under **Phones connect through** beside Tailscale and Dev Tunnels, with what it needs, and the Mobile tab shows its buttons, such as its sign-in. A choice of it stays when that plugin is off; Tailscale serves the page meanwhile, and **Try again** goes back to it once the plugin runs.

### Your own HTTPS address

When the VPN runs on your router, or this computer is in no VPN that CodeAlta knows, CodeAlta Desktop can use an HTTPS address of yours. Run a reverse proxy on this computer to serve that address and forward to the **Port on this computer** at `127.0.0.1`. This computer and the phone must trust its certificate. Keep the address inside your VPN. The proxy must keep the `Host` header of the phone, or name `127.0.0.1` with that port.

1. In **Settings > Extensions > Mobile**, choose **My own HTTPS address** under **Phones connect through**.
2. Type the address in **Your HTTPS address**, such as `https://desk.example:8443`: a name and a port if it has one, with no path, user name or password. Then **Apply**.
3. Connect the phone to your VPN and scan the QR code of the Mobile tab.

CodeAlta opens the address from this computer first, and shows the QR code only when the address answers with this page. Until then, the Mobile tab says why:

- **An HTTPS address is needed**: type yours in **Settings > Extensions > Mobile**.
- **The address does not reach the phone page**: check that this computer is connected to the VPN and trusts the certificate, and that the proxy forwards to the port, keeps the `Host` header, and neither redirects nor asks for a sign-in of its own. Then choose **Try again**.

An address that doesn't start with `https://`, or that has a path, a user name or a password, is refused on **Apply**, and the network in use stays. When CodeAlta starts before the VPN is connected, choose **Try again** once it is. A node doesn't offer this choice.

## Without Tailscale: Dev Tunnels

A [Dev Tunnel](https://learn.microsoft.com/azure/developer/dev-tunnels/overview) of Microsoft gives the phone page an HTTPS address, such as `https://bold-tree-x1y2-2584.euw.devtunnels.ms`, that only your GitHub account opens: nothing to install on the phone, and nothing to change on your router.

1. Install the [Dev Tunnels command line](https://learn.microsoft.com/azure/developer/dev-tunnels/get-started) (`devtunnel`) on the computer, for example with `winget install Microsoft.devtunnel` on Windows or `brew install --cask devtunnel` on macOS.
2. In **Settings > Extensions > Mobile**, choose **Dev Tunnels** under **Phones connect through**, then **Apply**.
3. The first time, the Mobile tab asks you to sign in: **Sign in with GitHub** opens the page of GitHub in your browser.
4. Scan the QR code. The first time, the phone asks you to sign in with the same GitHub account, then opens the page.

CodeAlta makes the tunnel once, in your account, and keeps it, open to your account alone: its address stays the same, and the phones connected stay connected. The tunnel serves while CodeAlta runs with the plugin on. Dev Tunnels has [limits](https://learn.microsoft.com/azure/developer/dev-tunnels/faq) on the use of a tunnel; the phone page is light.

## Spaces

With more than the Default space, the **Mobile** card of **Settings > Plugins** has a chip with its [spaces](../spaces.md#what-a-space-has). The phone then lists, opens and acts on the sessions of those spaces only, and a new session goes to one of them. The [work items](#work-items) are those of the projects of those spaces. A plugin in every space shows every session. The limit holds for the other machines too: their sessions, questions, images and notifications are kept to those spaces, and a session whose space cannot be matched is not shown. For a new session, the phone loads the model tiers of the destination space. The agent prompts, providers and individual model choices come from the machine.

## Security

- The page is served by CodeAlta on `127.0.0.1` only. Tailscale Serve publishes it at `https://<computer>.<tailnet>.ts.net:2584` to the devices of your tailnet, with a certificate of Tailscale. No other device of your network reaches it.
- The QR code holds a pairing token. A phone that scans it gets a key of its own, which it keeps, and every request needs it. CodeAlta keeps neither on disk, only their fingerprints, so no program of the computer can read them there. After CodeAlta restarts, the Mobile tab shows a new code; the phones already connected stay connected.
- **Reset access**, in **Settings > Extensions > Mobile**, disconnects every phone and makes a new code: every phone has to scan it.
- An image reaches the phone by an id, never by its path: a file of a prompt or an image of a tool is read from the files of its session only, and a picture of the disk is read only when an answer of that session shows it, the way CodeAlta Desktop shows it. A picture whose link names another computer, such as `\\server\share\a.png`, is never read.
- The output of a tool stays on the computer until you open its call. Opening a call sends at most 2,000 characters of it, reading it full screen sends up to 32,000 at a time, and copying it sends all of it. Commands, folders and file paths of tool calls do reach the phone.
- A file reaches the phone only when you tap a link to it in an answer or in a prompt you sent, up to 32,000 characters at a time. The server looks for that link in that message, so a file the phone reads is always named in the history of the session. It may be any text file of this computer, also outside the project, as on CodeAlta Desktop: a phone you connected can read any of them by sending a link to it, so treat it as you would this computer. A prompt from another session, a job or a reminder opens no file. A link that names another computer, such as `\\server\share\file`, is never followed, whether it is a file or a picture.
- The plugin publishes one port of the computer on the tailnet, 2584 unless you change it, and nothing else. It never changes what you serve with Tailscale Serve on other ports, and when the port already serves something else, it leaves it and says so.
- After you rename the computer, CodeAlta publishes the page again under the new name when it starts. Tailscale can only take off the old address together with everything else it serves: CodeAlta does it when the page is all Tailscale Serve publishes, and otherwise leaves the old address, which no longer answers; `tailscale serve reset` removes it with the rest.
- With **Show my other machines on the phone** on, a phone can do through this computer what this computer may do on those machines, and no more: each machine checks the permissions of this computer. **Reset access** cuts a phone from all of them at once. A machine reads a session for the phone only with **view**, and the prompts that wait, the images of a session and the output of its jobs reach the phone with it.
- On a node, the five-minute code is printed by a command that any program of the same user can run. A session in the default `node` [sandbox](../sessions/sandbox.md) reaches neither the key of the node nor its local control nor the port of the page, so it cannot pair a phone or answer its own request. A session that runs without a sandbox holds everything its user holds on that machine, this included: keep sessions of a node sandboxed.
- Turn the plugin off in **Settings > Plugins**: the page stops, and Tailscale no longer serves it.
- Through Dev Tunnels, only the GitHub account of the tunnel reaches the page, and every request needs the key a phone gets with the QR code, as with Tailscale. The tunnel goes through the servers of Microsoft, over HTTPS, and so does the pairing token of the QR code, in the address the phone opens. Going back to Tailscale, or turning the plugin off, stops the tunnel.
- With your own HTTPS address, what opens that address opens the sign-in page: keep it inside your VPN. To check the address, CodeAlta asks the page there for a random id made at each start. The id says nothing else and gives no access; every other request for your sessions needs the key of a phone.

## Settings

**Settings > Extensions > Mobile** is there while the plugin is on. The gear button of the **Mobile** card of **Settings > Plugins** goes to it too.

<figure class="alta-figure my-4" style="max-width: 44rem;">
  <img src="{{site.basepath}}/img/alta-desktop-mobile-settings.webp" alt="Settings, Mobile page of CodeAlta Desktop: Connect a phone with its Open the Mobile tab button, how phones connect and the two ports, the address on the tailnet (blurred) and Reset access" loading="lazy">
  <figcaption class="small text-secondary mt-2">The Mobile page of Settings.</figcaption>
</figure>

- **Connect a phone**: **Open the Mobile tab** closes Settings and shows the QR code to scan.
- **Phones connect through**: **Tailscale**, **Dev Tunnels** (see [above](#without-tailscale-dev-tunnels)), or [**My own HTTPS address**](#your-own-https-address).
- **Your HTTPS address**: with your own address, the one phones open.
- **Port on this computer**: the port of the page on `127.0.0.1`, 2584 at first.
- **Port on the tailnet**: with Tailscale, the HTTPS port Tailscale Serve publishes the page on, 2584 at first.
- **Address on the tailnet** or **Address of the Dev Tunnel**: the address of the page while it is served.
- **Reset access**: disconnects every phone and makes a new code. Every phone has to scan it.

**Apply** moves the page to the new ports at once: Tailscale stops serving the old port and publishes the new one, and phones scan the new QR code of the Mobile tab. A port is a number from 1024 to 65535.

The developer instance (`--dev`) uses port 2588 instead of the saved ports. Pair phones with its own Mobile tab; its settings and **Reset access** do not affect the normal instance.
