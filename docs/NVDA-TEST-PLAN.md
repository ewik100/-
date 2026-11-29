# OpenMUD NVDA regression test plan

This checklist must be completed on Windows with a current NVDA release. A successful .NET build does not prove that NVDA speaks every live-region update.

## Screen-reader behavior
- Start NVDA before launching OpenMUD; verify the window title, connection fields, buttons, status, session list, history and command input are announced with meaningful names.
- Connect to a local test MUD server and send a short message, a message longer than 320 characters, Cyrillic text, ANSI-colored text and a message containing punctuation.
- Send 20 distinct messages with minimal delay. Verify each complete message is announced once and in arrival order; check that none is truncated or silently skipped.
- Send messages while another session is selected. Verify the announcement identifies the originating session and does not corrupt the selected session's history.
- Trigger connected, disconnected, invalid-port, socket-error and Perl-runtime status events; verify each is announced.
- Use Ctrl+R to repeat the complete latest message. Use Ctrl+L, Ctrl+I, F6, Alt+1…6 and Ctrl+Tab / Ctrl+Shift+Tab without a mouse.

## Stability and resource checks
- Run a scripted stream of at least 100,000 short messages across several sessions; compare server-sent sequence numbers with the client log and history to detect loss or reordering.
- Keep the client connected for at least 60 minutes while sampling private bytes, working set, handle count and thread count. Repeat connect/disconnect cycles.
- Create and cancel Perl timers, close the application, and verify that the Perl process exits and no OpenMUD child process remains.
- Fill the bounded UI queue under load, then verify that the UI remains responsive and shutdown completes without deadlock.
- Confirm history and session limits remain bounded and that reconnecting does not duplicate handlers or timers.

## Release gate
Do not claim full NVDA compatibility or leak-free operation until the tests above pass on a real Windows machine with NVDA. Record NVDA version, Windows version, test server, message counts and before/after resource measurements.
