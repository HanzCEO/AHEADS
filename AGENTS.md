# Agent notes

## Commit before building

After completing requested repository changes, commit the changes for the task,
then run `build.ps1` to build the mod.

## Do not launch Ravenfield on your own

Never start the game (`ravenfield.exe`, `steam://rungameid/636480`, `Start-Process`, Steam, or
anything that launches it) unless the user explicitly asks you to run the game in their current
message. This includes "verify the change", "test it", "check the log", and any resumed or
continued turn after a restart — in those cases stop and ask the user to launch the game and
report back.

`build.ps1` builds and deploys only; it does not launch the game. Keep it that way.
