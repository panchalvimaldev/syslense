# Example log source definitions

These files are **illustrative only**. They describe made-up tools to show how an in-house application's log is
read through configuration. SysLense never loads them by default (SPEC §5.5), and nothing in the product knows these
tools.

| File | What it shows |
|---|---|
| `example-archiver.json` | A made-up backup/archive tool: a custom line pattern with a `[thread]` group, two **jobs** (`backup`, `upload`) whose start, end and failure lines become runs with duration and size, and two event rules. |

To use one as a starting point:
1. Copy it.
2. Change `Name`, `Folder` and `FilePattern`.
3. Adjust the patterns to your log. The log source wizard on the Server (**Log wizard**) lets you paste sample lines and see the result as you edit.
4. On the monitored server, from an elevated prompt, run:

   ```powershell
   syslense-agent applog-add --file example-archiver.json
   syslense-agent applog-test --source ExampleArchiver
   ```

The test suite checks that `example-archiver.json` reads the fixture `tests/fixtures/customlogs/archiver/`, so the
example stays correct.
