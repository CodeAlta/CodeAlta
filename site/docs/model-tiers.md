---
title: Model Tiers and Fallback
---

# Model Tiers and Fallback

Instead of a model, a session can run on a tier: **Complex** for hard work, **Standard** for everyday work, and **Quick** for searches and simple tasks. Each tier is a list of models you choose, the preferred first. A session on a tier takes the first of them whose provider is ready.

When a provider runs out of quota or stays unavailable, the fallback can move a session to the next model of its tier, so the work goes on with another model or another account. When every model of the tier has reached its limit, the session can resume by itself once a limit resets.

## Set the tiers

In CodeAlta Desktop, open **Settings > Models** and its **Tiers** tab.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-model-tiers.webp" alt="The built-in model tiers and a custom Review tier in Settings > Models > Tiers" loading="lazy">
  <figcaption class="small text-secondary mt-2">Settings > Models > Tiers: the models of each tier in order, and the fallback.</figcaption>
</figure>

- Each row of a tier is a provider, a model and the reasoning efforts to use, the preferred first. **Add a model** adds a row, and its `×` removes it. An [agent of the ACP registry](model-providers/acp-agents.md) is a provider like the others, with the models it lists once tested.
- Drag a row by its grip to move it in its tier or into another tier. On the grip, `Alt+Up` and `Alt+Down` move it in its tier, `Alt+Left` and `Alt+Right` to the tier beside it.
- Click the model name of a row to choose another model: the row keeps its place, and the efforts the new model offers.
- The heading of a tier says the model it gives now, or **No model ready** when none of its providers is ready.
- A row whose provider is no longer configured is shown in red. A provider deleted in **Settings > Providers** leaves every tier by itself; a provider given another key keeps its rows under the new key.
- A provider that is only in some [spaces](spaces.md#providers-of-a-space) is named with them, as **Only in Work**: its models count only in the sessions of those spaces.

Every change is saved at once.

## Your own tiers

In **Settings > Models > Tiers**, choose **Add a tier**. Give the tier a name such as `review`, a display name for the Agent chip, and a short description that tells agents when to use it. You can add up to eight tiers. A name starts with a lowercase letter or digit, can be up to 32 characters, and uses lowercase letters, digits and hyphens.

Use **Edit** to change the display name or description. Use the arrows to reorder your tiers after **Complex**, **Standard** and **Quick**. To change the name used by commands, create a tier with the new name and update the skills and automations that use it before deleting the old tier.

Pick the tier in the **Agent** chip or pass its name to a command such as `alta session create --tier review`. If you remove a tier, its sessions keep their current model and no longer use model fallback.

## Use a tier

Once tiers are set:

- the model list of the **Agent** chip below the prompt shows **Complex**, **Standard** and **Quick** first, followed by your own tiers, each with the model it gives now. Choosing one puts the session on that tier (see [Agent prompt, model and permissions](workspace/prompt.md#agent-and-model));
- a new session starts on **Standard**, also one an agent creates without naming a model;
- agents give a tier to the sessions they create, **Quick** for a search and **Complex** for a hard problem, with `alta session create --tier quick`. The instructions of a session list the tiers, and `alta model resolve --tier` answers which model a tier gives now.

## Adaptive

With **Adaptive**, CodeAlta runs each turn you send on the models of a level, which can come from different providers:

- the turn runs on the model of the level of the session: **Low**, **Medium**, **High** or **Max**;
- the session is told that critics review the code it changes, and asks for that review itself once a change is complete: before it reports it, and before it pushes or merges it;
- the critics of the level review the change, each in a session of its own: they get the request and the diff, read the code and run the tests, and never edit. The timeline shows each review as a child session;
- their verdict comes back to the session as a message from CodeAlta, shown as **Adaptive review**: what they found, which it checks and fixes, or their approval. It waits for that verdict before a push or a merge;
- when a turn ends with code nobody reviewed, CodeAlta reminds the session once, shown as **Adaptive reminder**. CodeAlta never starts a review by itself;
- a level without critics has the model of the turn recheck its change against each requirement of the request instead, shown as **Adaptive recheck**.

Critics of another family of models see other mistakes: in November 2026, GPT-6.1 Sol for the turns with Claude Sonnet 5.5 as the critic solved as many hard tasks of real repositories as Claude Opus 5.5 alone, for about a quarter of its cost, and more Terminal-Bench tasks than any model alone.

<figure class="alta-figure my-4">
  <img src="{{site.basepath}}/img/alta-desktop-adaptive.webp" alt="The Adaptive tab of Settings > Models: Set up Adaptive turned on, a line saying the levels are the recommended ones, and a table of the four levels with the model of their turns, its effort, their critics and the Default level" loading="lazy">
  <figcaption class="small text-secondary mt-2">Settings > Models > Adaptive: the model and the critics of each level.</figcaption>
</figure>

### Set up the levels

In **Settings > Models**, on the **Adaptive** tab, turn on **Set up Adaptive**.

- When the providers you signed in to have models CodeAlta tested (such as Codex and Claude Code), turning it on sets the four levels with them. Later, **Recommended for your accounts** lists them again whenever your levels differ, and **Use the recommended levels** puts them back.
- Otherwise, the table of the levels has a **Choose a model** button on each row: give each level you want its model, then its critics with **Add a critic**, up to three. The reasoning effort of each model is beside it. A level needs only its model: without critics, its changes are rechecked.
- The **Default** column sets the level a session takes when you choose Adaptive without a level. The bin at the end of a row clears that level.

To choose the models yourself: for the turns, a strong model that is inexpensive per task (one that uses few tokens, whatever its price per token); for the critics, models of another family. Independent leaderboards such as [Artificial Analysis](https://artificialanalysis.ai/) compare models by their results on coding tasks and their price.

To use different models in a [space](spaces.md#new-sessions-and-tools), open **Settings > Spaces**, choose the space and go to **New sessions**. Set **Adaptive** to **Customize**. The space starts with a copy of the global levels it can use. Its choices replace all the global levels, even if you clear every row. **Use the global settings** removes the copy.

Whether you customize Adaptive or not, the space skips levels and critics whose providers are outside the space. If the chosen level is missing, the session uses the nearest available level, preferring the cheaper one on a tie. With no levels, Adaptive is unavailable.

### Use Adaptive

In the model list of the **Agent** chip, Adaptive comes after the tiers, with its levels and what each runs. Choose a level: the session moves to the model of that level, of another provider when it needs to, and its next turns run on it. While Adaptive is not set up, choosing it says so and offers **Open Settings**. Choosing a model or a tier yourself takes the session off Adaptive.

- What is reviewed is read from git: the files that changed since the last review of your request, or since its start. Documentation alone, or a commit of what was there, is not reviewed. Without git, it goes by the files the tool calls say they changed, which not every provider reports.
- When the folder also holds changes that are not the session's (a branch it checked out, a pull), the session names the commit its change starts from.
- A request is followed until your next prompt: what the session does after a sub-agent answers or a background job ends is part of it.
- A critic is read-only: it has no tool that writes files.
- The agent starts the review with `alta adaptive review`, and `alta adaptive status` says where a session stands.
- CodeAlta CLI runs a session on Adaptive with `--tier adaptive`, or `--tier adaptive:high` for a level (see [CodeAlta CLI](command-line.md)).

## Tiers of a space

The tiers and the fallback of **Settings > Models** are the usual settings: those of the Default space and of every space that has none of its own.

A [space](spaces.md) can have tiers and a fallback of its own: in **Settings > Spaces**, open the space and set **Model tiers** to **Customize** in its **New sessions** section.

- The space starts with a copy of the global tiers, including your own tiers, and replaces them for the sessions of that space (including any tier it leaves empty). Add, edit or remove tiers in the space to change what its sessions can use.
- **Add a model** offers the providers of the space, so a provider you keep for that space alone, such as a work account, goes in its tiers. A row whose provider is not in the space says **Not in this space**.
- The fallback switch, its two boxes and the resume when the limit resets are the space's own. Until you change them there, the space follows the fallback of Settings > Models.

With **Use global**, the space has the usual settings again, and the section says what each global tier gives.

Wherever its tiers come from, a session never takes a model whose provider is not available in its space (see [Providers of a space](spaces.md#providers-of-a-space)).

## Fallback when a provider fails

The fallback is off until you turn on **Fall back to the next model of the tier when a provider fails**, on the **Tiers** tab of **Settings > Models** or in the **New sessions** section of a space with tiers of its own. Its two boxes choose the failures it acts on, both by default:

- **Quota reached**: the quota, the usage limit or the credits of the account are used up, or the provider limits requests for more than a minute;
- **Provider unavailable**: the provider stays unavailable (outage, overload, network) after its own retries, or the account cannot use the model (unknown to the provider, or not in the plan of the account). For a model the account cannot use, the session goes on with the next other model of the tier, which can be another model of the same provider.

Any other failure stops the session: a sign-in problem, a tool or a test that fails, a conversation too long for the model, a run you stopped.

- A session on a model you chose yourself falls back along the tier where that model comes first.
- The fallback only uses the models you listed: listing a model of a provider is what allows CodeAlta to use that account.
- A provider whose limit is reached is skipped, with all its models, until the limit resets: at the time the provider gives, or 15 minutes later when it gives none.
- The session keeps its permission mode, or takes a narrower one when the new provider does not offer it: a fallback never lets a session do more without asking you.

When a session falls back:

- its timeline shows a **Model changed after a failure** card, with the model it left and the model it now runs on;
- a notification says so, with **Show** to open the session;
- the session receives a message from CodeAlta that asks the agent to continue the task, and to check what an interrupted command or edit already did before it runs it again;
- a session that delegated the work gets the answer of the run that continues, not the failure.

When no other model of the tier can take over, a warning card says so: choose another model, or send again once the limit resets. With **Resume when the limit resets** on, the session waits for the reset instead (below).

## Resume when the limit resets

Turn on **Resume when the limit resets**, under the fallback switch, and a session that stopped on a limit, with no other model of its tier to take over, goes on by itself when the earliest limit of its tier resets. It acts on quota and usage limits only, so it is offered while the fallback acts on **Quota reached**.

- The warning card says when and with which provider: **Resumes at 14:05 with Claude Code**. It offers **Resume now**, which tries the tier at once (useful once you bought credits or the limit reset early), and **Cancel**.
- The resume time is the reset time the provider gives, or 15 minutes later when it gives none.
- At that time, the session takes its tier again in order: the first model whose provider is available, the preferred one first. It receives the same message as after a fallback, which asks the agent to continue the task and to check what an interrupted command or edit already did. A **Session resumed** card says which model it took.
- If the limits are reached again, the next reset is waited for, at most the number of times in a row you set in **At most … times in a row** (5 by default). A prompt you send yourself starts the count again.
- A prompt sent to the session while it waits, by you or by an agent, cancels the resume: the session works on that prompt instead. So does any other run of the session meanwhile, such as the result of a background job or the message of a sub-agent. **Automatic resume cancelled** says so in the timeline.
- Only a run that stopped on a limit is resumed: a session that ended its task never is.
- A session that delegated the work waits as for a fallback: it gets the answer of the run that resumes, and hears of the failure only when the resume is cancelled or the resumes in a row are used up.
- A resume that waits is kept when CodeAlta closes: it starts at its time after CodeAlta starts again, or at once when that time has passed.

## In the file

The tiers and the fallback are the `[models]` table of `~/.alta/config.toml`. Each entry is `provider:model`, followed by `@` and the reasoning efforts in order; the provider is the key of a provider of the Providers page:

```toml
[models.tiers]
complex  = ["claude-code:opus@high,xhigh", "codex:gpt-6.1@xhigh", "copilot:claude-opus-4.6@high"]
standard = ["claude-code:opus@medium", "codex:gpt-6.1@medium"]
quick    = ["claude-code:haiku", "codex:gpt-6.1-mini@low"]

[[models.custom_tiers]]
name = "review"
label = "Review"
description = "Review code with a model from a different family."
models = ["codex:gpt-6.1-sol@high"]

[models.fallback]
enabled = true
on = ["quota", "unavailable"]   # the failures to fall back on; both by default
resume = true                   # resume by itself when the limit resets; off by default
max_resumes = 5                 # automatic resumes in a row, from 1 to 50; 5 by default
```

The tiers of a space are in the file of the space, with the built-in tiers under `new_sessions.tiers`, its own tiers under `new_sessions.custom_tiers`, and its fallback under `new_sessions.fallback` (see [Files](spaces.md#files)):

```yaml
new_sessions:
  tiers:
    standard: ["work-claude:opus@medium", "codex:gpt-6.1@medium"]
  custom_tiers:
    - name: review
      label: Work review
      description: Review code with the work account.
      models: ["work-codex:gpt-6.1-sol@high"]
  fallback: { enabled: true, on: [quota], resume: true, max_resumes: 3 }
```

A space without `tiers` or `custom_tiers` takes the tiers and fallback from `config.toml`. Setting `custom_tiers: []` alone keeps an empty override instead of inheriting the global tiers. A space with its own tiers can leave `fallback` out to use the global fallback.

The global settings for Adaptive are in `[models.adaptive]`: a table for each level, with the model of its turns and its critics, written as the targets of a tier with one reasoning effort.

```toml
[models.adaptive]
level = "medium"   # the level of a session put on Adaptive without one; medium by default

[models.adaptive.low]
model = "codex:gpt-6.1-terra@medium"
critics = ["claude-code:haiku@xhigh"]

[models.adaptive.medium]
model = "codex:gpt-6.1-sol@medium"
critics = ["claude-code:sonnet@high"]   # none: the model rechecks its change

[models.adaptive.max]
model = "codex:gpt-6.1-sol@xhigh"
critics = ["claude-code:fable@high", "claude-code:opus@high"]
```

The keys `code`, `escalate` and `recheck` of the first Adaptive are read and ignored: such a file still loads, and Adaptive needs its levels.

## CodeAlta TUI

CodeAlta TUI has no page for the tiers and does not offer them, nor Adaptive, in its model list. Its agents still use the tiers of the file with `alta session create --tier`.
