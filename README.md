# Herrick.Dev

[![Test](https://github.com/aherrick/Herrick.Dev/actions/workflows/test.yml/badge.svg?branch=main)](https://github.com/aherrick/Herrick.Dev/actions/workflows/test.yml)

A Windows tray app with a dashboard for the apps, websites and paid services you run. It shows what's live or in review, what you've spent this month and what needs you. It runs on your own PC with your own accounts, and it only reads, unless you tell it to run a failed build again.

![The dashboard with made-up accounts: what needs attention, what's good to know, then apps, websites, spending, GitHub's minutes and builds, and Azure](assets/home.png)

## Install

1. Get the installer from the [latest release](https://github.com/aherrick/Herrick.Dev/releases/latest): `win-x64` for most PCs, `win-arm64` for ARM ones. Windows may warn that it isn't signed: choose **More info**, then **Run anyway**.
2. The dashboard opens at `http://localhost:7342`, and the app stays in the tray. Until you connect an account, all it does online is look for a new version of itself on GitHub.
3. Choose **Add connection**, or right-click the tray icon, choose **Open settings** and fill in your keys there.

New versions install by themselves. The app looks for one when it starts and then every 15 minutes, and restarts to install it once you've been away from the dashboard for 10 minutes. To get it right away, right-click the tray icon and choose **Check for updates**. That menu also starts the app with Windows.

When something new needs attention, such as a site that's down, a build that failed or a domain about to expire, you get a Windows notification. Click it to open the dashboard. **Dismiss** what you're done with, one by one or all at once, and it's gone. It only comes back when it happens again, such as the next time that build fails. Hover over **Dismiss** to see when that is, or see them all on the connection's page.

**Info** is for what you may want to know though nothing's wrong. You get a Windows notification for that too, and dismiss it the same way:

- **About you on GitHub:** where someone mentioned you, assigned you or asked for your review, and what's new in the pull requests and issues you opened. Each one goes away once you've read it on GitHub, and comes back when something else happens there. Dismissing it doesn't mark it as read on GitHub.
- **In your GitHub repositories:** the open pull requests and issues of other people, whether you watch the repository on GitHub or not. Those of bots, such as Dependabot, stay out. Each one goes away once it's closed, and comes back when someone else comments on it, even if you've closed it.
- **From your customers:** what they write about your apps in the App Store. Each review goes away once you've replied to it in App Store Connect, or after 30 days, and comes back if the customer changes it. Ratings that are only stars aren't in it. Neither is Google Play, which only shows its reviews to a key that may also reply to them.

**Needs attention** and **Info** are folded, with only how many things are on them, until something new comes in. Then that one is open, and what came in has a **New** tag. Once you've had it in front of you, it's folded again the next time you come to the page. Click a title to open or fold one yourself.

The other cards are open until you click their title. A closed one only shows what matters most, such as what this month costs or how many builds failed, and stays closed until you open it again.

## Settings

Your keys go in `%LOCALAPPDATA%\Herrick.Dev\appsettings.json`. The app creates it blank, and picks up what you change within seconds:

```json
{
  "Port": 7342,
  "Apple": { "IssuerId": "", "KeyId": "", "PrivateKey": "" },
  "Google": { "ServiceAccountKey": "", "BillingDataset": "" },
  "X": { "BearerToken": "" },
  "BrightData": { "ApiKey": "" },
  "Websites": { "Pages": [], "Domains": [] }
}
```

- Fill in a part to connect that account, and empty it to disconnect. Connecting and disconnecting in the dashboard changes this file for you.
- Azure and GitHub aren't in it, as they need no key.
- Apple's `PrivateKey` is the text of the `.p8` file on one line, with a space or `\n` for each line break.
- A `ServiceAccountKey` is Google's JSON file, pasted in as it is.
- A new `Port` counts after a restart.

**The keys are plain text**, so anyone who can open that file can use them. Never put it in a repository; this one's `.gitignore` leaves it out in case a copy strays in.

## Connections

Connect only what you use. The **Connections** tab shows every provider, connected or not. Open one to connect it, or to choose which of its repositories, apps or subscriptions to show. Before you enter anything, it lists the access each feature needs, any charges to expect and each step to take, with a link to where you do it.

| Provider | Shows | Connect it with |
| --- | --- | --- |
| Azure | Everything you have running, when it was last used and what it costs this month | The Azure CLI's sign-in |
| GitHub | The latest build of every workflow in your 15 most recently pushed repositories, with a button to run a failed one again and a link to your clone in VS Code, mentions of you, what's new in your own pull requests and issues, what other people open in your repositories, this month's charges, and which repositories use up your plan's Actions minutes | The GitHub CLI's sign-in |
| Apple | App Store versions and their review status, customer reviews, signing certificates and provisioning profiles | An App Store Connect team key (`.p8`), never your `.p12` |
| Google | Live versions, reviews and rollouts on Google Play, and what your Google Cloud projects cost this month. Set up only what you use | A service account key, and a billing export to BigQuery for the spending |
| X | API credits left, and how fast they're used | An app's Bearer token |
| Bright Data | Balance left and this month's charges | An API key with the Finance permission |
| Websites | Whether your sites are up, and when their certificates and domains expire | A list of addresses |

Azure and GitHub need no key, only their free command-line tools: the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli-windows) (`winget install Microsoft.AzureCLI`) and the [GitHub CLI](https://cli.github.com) (`winget install GitHub.cli`). If you've used `az login` or `gh auth login` on this PC, you're signed in already. If not, the dashboard takes you to the sign-in page. Those sign-ins can do more than read, but Herrick.Dev never does.

- Azure shows the directory your current subscription is in. For another one, pick a subscription there with `az account set` before you connect.
- GitHub shows the account that's active in the GitHub CLI. For another one, use `gh auth switch` before you connect.
- GitHub shows your plan and charges only to a sign-in that asked for them, so you get a code to enter on its page once. The permission is `user`, which covers your profile too, as there's none for billing alone. Everything else works without it.
- **Run again** repeats only the jobs that failed, with the same code as before. To build newer code, push it or start the workflow on GitHub.
- A repository gets a **VS Code** link when you have it cloned in a folder named `code`, `src`, `source`, `repos`, `git`, `dev` or `projects`, on a drive or in your user folder, or in `source\repos` or `Documents\GitHub` there.

## What the numbers mean

- Each source is checked on its own: every five minutes for websites, builds and what's new on GitHub, every ten for an app in review, hourly for other releases, customer reviews, balances and what GitHub charges, and daily for other billing, Azure resources and expirations. Balances and charges are also checked as soon as a new month begins. The round arrow on a card checks what's on it now, and turns until that's back. **Refresh all** checks every account.
- Under **Apps**, a name opens App Store Connect or Play Console, and the store beside it opens the app's page there, once it's live.
- Spending adds up day by day, beside last month's. What it's **on pace for** is what the month comes to if it goes on like it did until yesterday. The bars are what each of the past four months came to, as far as your accounts can tell, beside this one so far. Click one to show or hide that month's line, and pick an account or a service in the list above the graph to see only what that one cost.
- **Charges by service** lists what each account charged you for, month by month: the ten largest, and the rest once you open them. A **–** means there were none, as far as that account can tell. X doesn't say what you spent before you connected it.
- What you no longer have in Azure is folded at the end of Azure's charges, as in **3 deleted**, so that the rows above it are only for what's still there. What it cost still counts in the months it's from.
- Set a **Budget** on an account's page, and it comes under **Needs attention** once a month costs more than that.
- Under a prepaid balance is what you spent in the last 7 and 30 days, and how long it lasts at that rate. X only reports what's left, so there it's how far the balance fell, counted from when you connect it.
- **Actions minutes** are what's left for builds in your private repositories of the 2,000 a month that GitHub Free includes, or 3,000 with Pro. They're counted by price, as GitHub does, so a minute on Windows or macOS counts for more than one on Linux. Public repositories and your own runners use none. From 80% used on, that comes under **Needs attention**, as those builds stop or cost extra once the minutes are used up. Under the bar is what used the most, by repository and kind of runner. GitHub doesn't tell apps which workflow it was, so each links to that repository's builds.
- Azure doesn't record when something was last used. **Last used** is the last day it counted any requests, connections, pulls or the like, up to 90 days back. Some things, such as an App Service plan, have no such count.
- **Worth a look**, under Azure, lists what had no use in 30 days, apps that get hardly more than the 288 requests a day Azure sends to keep them awake, alert rules left behind by something you deleted, and whatever Microsoft ends its support for. Those that can wait are folded: support that lasts for another year, and anything else that costs nothing. **Dismiss** moves one to a closed group below, until it starts to cost something, has less than a year of support left, or there's another reason to look at it.
- When a check fails, the last good result stays, with its time. Something that never synced is **Unknown**, not $0. A total says what it leaves out.
- Failed checks are retried, with longer and longer waits. A rejected sign-in or key waits for you, under **Needs attention**.
- Prepaid credit counts as spent when it's used, not when you buy it.

## Your data

Everything is in `%LOCALAPPDATA%\Herrick.Dev`: the settings, a database with your history, what you were last notified about, and two weeks of logs. Your Azure and GitHub sign-ins stay with their CLIs. The app answers only your own PC, talks to each provider directly and has no telemetry.

**Disconnect** removes an account's keys, and **Clear history** deletes the rest of it. Updating or uninstalling the app leaves the folder alone, so to remove everything, uninstall the app and delete it.

## Build and release

You need the .NET 11 SDK (`winget install Microsoft.DotNet.SDK.11`).

```powershell
dotnet run --project Herrick.Dev           # the tray app, with the same settings and data as an installed one
dotnet test --project Herrick.Dev.Tests    # offline, with made-up accounts
```

Exit an installed copy first, as only one can use the port.

To add a provider, write one class in `Herrick.Dev/Providers`, like `X.cs`, register it in `Server.cs` and add its logo to `wwwroot/icons.svg`.

To release, push to `main`, then run the **Release** workflow in the Actions tab. It publishes the installers to a GitHub release, where installed copies find their update.

Licensed under the [MIT License](LICENSE). The providers' logos belong to their owners.
