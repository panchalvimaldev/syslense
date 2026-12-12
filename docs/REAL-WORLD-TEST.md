# Set up SysLense on a server and collect the results

Before the first release, SysLense runs for 7 days on at least two real servers with IIS and SQL Server (SPEC §10).
This guide covers one server. Repeat it on the second, and choose two that differ: for example one with many sites
and one with a busy database.

## Before you start

- Permission from the server's owner.
- Windows Server 2016 or later, 64-bit, and an account that is a local administrator.
- Microsoft Edge, Chrome or Firefox on the server. Internet Explorer does not work.
- A database administrator who can run one script in SQL Server.
- About 5 GB free on the system drive.

Setup does not restart the server, IIS or SQL Server.

## Day 0: install (about 15 minutes)

1. **Run `SysLense-Setup-<version>.exe` on the server** and follow the wizard. Windows may say that the publisher is
   unknown, because the program has no paid code-signing certificate: choose **More info**, then **Run anyway**.
2. On the last page, leave **Open SysLense in the browser** ticked and click **Finish**. Sign in with your Windows
   administrator account. The browser warns about the certificate, because SysLense made it itself: continue.
   Later, open SysLense from the Start menu.
3. **Give it read access to SQL Server.** In SysLense, open **Settings** and go to **SQL Server**. Click **Copy script**,
   and have the database administrator review it and run it in SQL Server Management Studio, on each SQL Server
   instance of the server. It grants read permissions only.
4. **Check after 10 minutes.** The **Overview** page should say **Online** and show the first charts. Messages about
   SQL Server or a failing collector say what to do.

## Day 1: first look (about 10 minutes)

1. Open **Health check**, choose **Last 24 hours**, and click **Run health check**.
2. Read the findings and note any that are wrong.
3. Tick **Anonymise** and click **Export as HTML**.
4. Send the file, so that problems are fixed early.

Some findings need more time: index use is read at night, index fragmentation in the night of Sunday, and disk growth
needs several days.

## Day 7: results (about 20 minutes)

1. Run the health check again for **Last 7 days**, and export it with **Anonymise** ticked.
2. Open **Task Manager**, tab **Details**. Right-click a column heading, choose **Select columns**, and tick **CPU time** and
   **Peak working set (memory)**. Write down both values for `syslense-agent.exe` and `syslense-server.exe`.
3. Go through the findings with the server's owner, and fill in the table.

| | Target | Server 1 | Server 2 |
|---|---|---|---|
| Windows / SQL Server version | | | |
| CPUs / RAM / sites / databases | | | |
| Hours since the install or the last restart | | | |
| `syslense-agent.exe`: CPU time | See below | | |
| `syslense-agent.exe`: peak working set | Under 150 MB | | |
| `syslense-server.exe`: CPU time / peak working set | No target | | |
| Overview: still Online, no errors | Yes | | |
| Findings that are true | | | |
| Findings that are wrong, and why | None | | |
| Known problems it missed | None | | |
| Uninstall left nothing | Yes | | |

**CPU target:** the Agent's CPU time, divided by (hours × number of CPUs), must be under 1%. On a server with 8 CPUs, 7 days
(168 hours) allow 13 hours 26 minutes of CPU time.

## Before you send anything

The anonymised report replaces server, database, table and user names and IP addresses. It does **not** replace job
names, custom log names, URLs and file paths, so read it first. Do not put results in the repository: it is public.

## Remove it

Windows **Settings > Apps > Installed apps** (or **Control Panel > Programs and Features**), **SysLense**, **Uninstall**. It
asks whether to delete the collected data too.

The uninstaller cannot remove the SQL Server login. The database administrator drops the user
`NT SERVICE\SysLenseAgent` in the databases where the script created it (`msdb`, the user databases, and `master` if it
is there), and then the login with the same name.

## If something goes wrong

| Problem | What to do |
|---|---|
| Setup says SysLense did not start | The message says which service. The reason is in Event Viewer, **Windows Logs > Application** |
| The web page does not open | Open it on the server itself, from the Start menu |
| The sign-in is refused | The account must be a local administrator |
| Overview says it cannot read SQL Server | Run the script from **Settings** on that instance, and wait a few minutes |
| "Only shared memory is enabled" | SQL Server needs TCP/IP or Named Pipes (SQL Server Configuration Manager). That needs a restart of SQL Server, so agree on a time |
| No IIS data | Logging is off for the site, or it has had no visitors. IIS writes its log with a delay |
| You suspect SysLense slows the server | Stop the services **SysLense App** and **SysLense Agent** in **Services**. Nothing else depends on them |
