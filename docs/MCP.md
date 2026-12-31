# AI in PDC, through MCP: the plan

Goal: ask an AI app for something ("make me a Debian VM with nginx on it") and have PDC do it, once you've seen exactly what will happen and approved it in PDC. It's optional and off until you turn it on.

**Status:** all four parts are built and tried on the demo server with a real MCP client. Ask PDC has also been used on a real host, with a real key and throwaway guests. Still to do: a try with Claude's own apps.

**Read with:** the MCP mockup in the PDC redesign canvas. Names and numbers in it are made up.

## Decisions

| Topic | Decision | Why |
|---|---|---|
| How AI gets in | PDC is an MCP server. Any AI app that supports MCP can use it. | No API key in PDC, and you keep the AI app you already use |
| Connection | A small program, `pdc-mcp.exe`, that the AI app starts. It talks to the open PDC through a Windows named pipe that only your Windows user can open. | No network port, so nothing else on the network can reach it |
| When it works | Only while PDC is open, signed in and the switch is on | Nothing can happen behind your back |
| New AI apps | The first time one connects, PDC asks you whether to let it in | Any program you run could start `pdc-mcp.exe` |
| Who approves | You, in PDC's window. There is no tool for approving. | The AI must not be able to say yes to itself |
| What runs | The request PDC stored and showed you, not a new one from the AI | What you approve is what happens |
| A chat box in PDC | **Ask PDC**, with the same tools, permissions and approvals | It needs an API key from each person, so it's separate from the switch |

## The MCP page

A new **MCP** entry in the sidebar, with a badge for how many requests are waiting.

- **Switch:** On or Off, with a line saying what that means now. Turning it off refuses everything waiting and disconnects every app. Something PVE has already started carries on, and the page says so.
- **Feed:** newest first, with what's waiting for you always on top. Filters: All, Waiting, Changes, Looked at.
- **Connected apps:** each with when it was last used, and **Disconnect**.
- **What AI may do:** the permissions below.
- **Connect an app…:** the settings to copy into an AI app, with a button that copies them.

If PDC isn't in front when a request arrives, Windows shows a notification. Clicking it opens the request. You can't approve from the notification, because it's too small to show everything.

## What a request shows

| Part | Where it comes from |
|---|---|
| **Create**, **Change**, **Delete** or **Run**, and the thing's name | PDC, from the real request |
| Every setting that will be used, including the ones PDC filled in, which are marked | PDC |
| For a change: before and after | PDC, read from the host at that moment |
| For a delete: what goes with it (disks, snapshots, volumes) and whether there's a backup | PDC |
| For a command or a compose file: all of it, word for word | The AI, shown as it will run |
| **Why, in the AI's words** | The AI. Labelled as that, because it could be wrong. |

MCP doesn't pass on what you typed, so PDC can't show it. The AI's reason is the nearest thing.

**Jobs with several steps** are one request with a numbered list, approved once: create the VM, start it, run this script. PDC shows each step as it happens, and stops at the first that fails. What was already made is kept, and the feed says what that is. A step can use something an earlier one made, but nothing else can be filled in later.

**Approve** checks that nothing has changed since the request was made. If it has, PDC shows the new details and asks again.
**Reject** can carry a short reason, which the AI gets, so "use local-lvm instead" leads to a better request.
**A request left alone** ends after 30 minutes, and does nothing.

AI apps often give up waiting: Claude's desktop app is reported to stop after about a minute, whatever the settings say. So a request answers straight away with "waiting for approval" and a number, and the AI uses `check_request` to find out how it went.

## What AI may do

| Group | At first | Can be set to |
|---|---|---|
| Look: guests, hosts, storage, Docker, tasks | Allowed | Allowed, Off |
| Read logs (they can have secrets in them) | Ask | Allowed, Ask, Off |
| Create and start | Ask | Allowed, Ask, Off |
| Change settings, stop, restart | Ask | Allowed, Ask, Off |
| Delete, or roll back to a snapshot | Ask | Ask, Off |
| Run commands and scripts | Ask | Ask, Off |

A request with several steps follows the strictest of them. A compose file counts as running commands, because it can ask for full access to the Docker machine.

**There are no tools for:** passwords, keys and `.env` values, users and permissions, the firewall, networking on the host, host shells, restarting or shutting down a host, removing storage, deleting backups, or PDC's own settings.

## The tools

| Group | Tools |
|---|---|
| Look | `list_guests`, `get_guest`, `get_host`, `list_storage`, `list_images`, `list_tasks`, `list_docker`, `get_container`, `get_stack` |
| Read logs | `read_task_log`, `read_container_log` |
| Create and start | `create_vm` (from a cloud image), `create_container` (LXC), `clone_guest`, `start_guest`, `take_snapshot`, `back_up_guest`, `start_docker` |
| Change | `change_guest`, `grow_disk`, `stop_guest`, `restart_guest`, `stop_docker`, `restart_docker` |
| Delete and roll back | `delete_guest`, `roll_back`, `delete_docker` |
| Run | `run_in_vm` (guest agent), `run_in_container` (LXC), `deploy_stack`, `run_docker_container` |
| Requests | `propose_job` (several steps), `check_request`, `cancel_request` (its own only) |

They call the same code as PDC's buttons, so the same checks and warnings apply.

- **`create_vm` installs the guest agent.** Cloud images come without it, and `run_in_vm` needs it. PDC signs in once over SSH with a key made for that VM, installs it, and takes the key out again.
- **`run_in_vm` can follow a start in the same job.** A VM that's off can't answer for its guest agent, so the plan checks its settings instead, and the step waits up to 5 minutes for the agent.
- **`run_in_container` goes through the host's shell**, because PVE has no API for it. PDC types a fixed `pct exec` line and the script travels as base64, so nothing in it can reach the host. PDC hangs up when it sees the end mark, and never types `exit`: the node drops output still on its way when a shell ends. It needs PDC to be signed in as root@pam.

## What commands print

The card shows it while the command runs, and keeps it afterwards. It isn't in the record, so for requests from other apps it's gone when PDC closes. Ask PDC keeps it with the chat.

- **LXC containers, Docker stacks and new containers:** a few times a second.
- **Linux VMs:** about every 1.5 seconds. The guest agent only gives output once a script ends, so PDC keeps it in a file in `/tmp` that only root can read, and reads that. The file goes when the script ends. If it can't be made or read, the output comes at the end.
- **Windows VMs:** at the end.

## Ask PDC, the chat

- It uses Claude through the Claude API, with each person's own key, and they pay for what they use. The default is Claude Haiku 5.5 (`claude-haiku-5-5`), and Claude Sonnet 5.6 and Claude Opus 5.6 are under **Model**. The list and its December 2026 prices are in `AskModel.All`, and in the README. A change of model counts from the next message, in the same chat.
- PDC shows the model and price before a key is added, on an empty chat and in the key box. The key is kept in Windows Credential Manager and only ever goes to Anthropic.
- It works whether the MCP switch is on or off, because adding a key is what turns it on.
- Requests appear in the chat as the same cards, and in the feed. Claude waits until they're answered.
- **Stop** takes back a request that's waiting. One that was approved carries on.
- If Claude's safety checks turn a question down, the API may let another Claude model answer it. Haiku has no such stand-in, so its answer is final.
- Answers can have headings, lists, tables, code with a **Copy** button, and links. A link always shows its full address.
- **Chats** lists the last 20 for this server. They're kept for 30 days after they were last used, in `%LOCALAPPDATA%\PDC\mcp\chats`, encrypted for the Windows account. Each can be deleted, or all at once, and forgetting a connection deletes its chats. That only covers this PC, not what Anthropic keeps.
- PDC opens on a new chat, because carrying on sends the whole chat again. A reopened chat is told how long it's been and to look again before changing anything, and a request that was never answered can't be approved any more.

## Privacy and tricks

- **What the AI reads goes to the company that runs it:** guest names, addresses, logs. PDC says so before you first turn it on.
- **Secrets are taken out first.** Values in `.env`, a container's settings and cloud-init are replaced with "(hidden)". Logs can't be cleaned reliably, which is why reading them asks.
- **Text from guests is marked as untrusted.** A log or a VM's notes could say "delete everything". The AI is told to treat it as data, but the real protection is your approval.
- **Names can't fake a request.** What PDC writes and what the AI writes look different, and hidden or odd characters are shown as codes.
- **Flooding is limited:** 10 requests can wait at once. After that the AI is told to wait.

## The record

Everything is kept for 90 days in `%LOCALAPPDATA%\PDC\mcp`, including rejected requests and what was looked at. It holds what the feed shows, so no secrets PDC knows about. PVE's own Activity shows the tasks as usual, and the two link to each other.

## Proved, and not yet

1. **Not yet:** that AI apps cope with "waiting for approval, check back" and don't just give up or ask again. If they don't, the call can wait up to 45 seconds before answering.
2. **Proved:** a packaged `pdc-mcp.exe` survives PDC being replaced while an AI app has it open, and connects again by itself. PDC runs it from `%LOCALAPPDATA%\PDC\mcp`, not from its own folder.

## Build order

1. **Looking, and the page:** `pdc-mcp.exe`, the pipe, letting an app in, the switch, the Look tools and the feed. Useful by itself: "why is my host's memory so high?"
2. **Asking:** requests, approve and reject, permissions, then create, start, change and stop.
3. **The sharp ones:** delete, roll back, run and deploy, and jobs with several steps.
4. **The extras:** a chat box in PDC, and commands in LXC containers.

Each one gets tests and a pass on the demo server, then a try on a real host with throwaway guests.
