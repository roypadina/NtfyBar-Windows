# Windows 11 smoke test

Allow 20 minutes after setup. Use a fresh test profile, an unpacked x64 build, and a disposable topic on an ntfy server you can read and publish to. Have a second topic on the same server, a second client to send and receive, and two small files, one a PNG. Use a server that requires sign-in for the wrong-password check. Run the app as a regular user and allow its Windows notifications.

## First run (2 min)

1. Start `NtfyBar.exe`, handle SmartScreen if prompted, then click **Set Up Later** in Welcome. Expect a bell in the tray or its overflow. Click it and expect **Set Up NtfyBar**.
2. Open setup again. Enter the server, sign-in and topic, leave **Share the clipboard** on, then click **Connect** and **Done**. Expect the ready screen, followed by a connected status at the bell. Start the exe again and expect the existing panel to open with one tray icon.

## Receiving (3 min)

3. Send two lines of text from the second client. Expect an unread dot and a new panel row. Paste into Notepad and expect both lines.
4. Send a PNG and paste into Paint. Expect a picture. Send another small file and paste into a different Explorer folder. Expect a copy of the file there and both originals in **Open Downloads**.
5. Quit from the tray menu, send another text from the second client, and start the app within five minutes. Expect the earlier history and the new text to appear once each. Expect the new text on the clipboard.

## Panel (3 min)

6. Send two more messages with different titles. Open the bell, select **Unread**, and open one row. Expect it to stay expanded as the unread count drops. Collapse it and expect it to leave the list. Switch to **All** and mark it unread again.
7. Search for one title, mark the result read, then undo. Expect the other message's unread state to stay the same. Delete the result and undo. Expect the same row back.
8. Mute the topic from a row menu and send text to it. Expect the message in the panel and on the clipboard without an incoming notification. Unmute, then pause from the panel menu and repeat. Expect a pause banner and the same delivery. Click **Resume**.

## Notifications (2 min)

9. Send text with an HTTP or HTTPS click link. Replace the clipboard text, then click the notification's **Copy** button and paste into Notepad. Expect the received text. Use **Open** on a fresh link notification and expect the browser. Click the body of another notification and expect the panel.
10. Send a file and use **Open folder** on its notification. Expect Explorer with the saved file selected. Send one more file after the previous burst has ended, then use **Open** and expect its default app.

## Sending (3 min)

11. Copy text and press **Ctrl+Alt+Shift+C**. Expect it on the second client and a read entry marked sent in the PC panel.
12. In **Publish**, enter a title, comma-separated tags and a message, choose a priority, and drop in a small file. Press **Ctrl+Enter**. Expect the second client to receive the message first and the file separately. Expect the message and file list to clear on success.
13. Enable the Explorer entry in **Settings > General**. Send one file through **Show more options > Send to > NtfyBar**. From PowerShell in the app folder, run `.\NtfyBar.exe --send "test file.txt"` with the path to the other file. Expect both on the second client and one tray icon.

## Settings (2 min)

14. In **General**, change the download folder and toggle the Explorer entry off. Expect the new folder after reopening Settings and the entry gone from Explorer. Restore both.
15. In **Topics**, try saving a topic name with a space, then correct it to the second test topic and save. Expect the invalid name to be rejected and the corrected topic to remain after switching pages. Send to both topics from the second client and expect the panel's topic picker to show only the selected topic.
16. In **Servers**, leave the saved password or token box blank and click **Test Connection**. Expect success and the secret to stay hidden. Open **About** and expect the app version and source and issue links.

## Failures (3 min)

17. Disconnect the test PC from the network. Expect a reconnecting banner once the connection drops. Try a short text send and expect a failure. Restore the connection and click **Try Now** if still reconnecting. Expect a connected status and delivery of a new message.
18. Enter a wrong password or token in **Servers** and test it. Expect sign-in to be refused. Save it, then expect a sign-in banner in the panel. Restore the correct secret and save. Expect the connection to recover.
19. Put the PC to sleep and wake it. Send a new message from the second client after wake. Expect it in the panel once.

## Look (2 min)

20. At 100% and again at 150% display scale, open the panel, Settings and Publish in both light and dark mode. Expect readable text and usable buttons. Scroll in a short Topics editor and check that Save stays accessible.
21. Send and expand a Hebrew title and message with numbers and a link. Paste Hebrew into Publish as well. Expect legible right-to-left text, numbers in order and no overlap with buttons.

## What automated tests cover

- **First run and Settings (2, 15, 16)** use simulated server replies to check setup, validation, saving, draft retention, hidden secrets and connection test results.
- **Receiving and the panel (3–8, 15)** cover stream replay and duplicate handling, the five-minute rule, attachment handling, stored history and read state, filters, read and delete with Undo, and pause and mute banners. The tests also cover older cached messages and expired attachments without waiting.
- **Sending and failures (11–13, 17–19)** cover hotkey parsing, file arguments, message and file requests, own sends, Publish draft retention on failure, reconnect logic and connection banners.
- **System (12, 19)** covers files dropped on Publish, a new stream at once after waking, and messages saved when Windows ends the app. Real sleep and a real sign-out still need the PC.

Use the PC checks for the parts that need Windows or an actual server, including tray and Explorer integration, notification clicks, clipboard paste, DPAPI, sleep and wake, and visual layout. For a failure, record the check number, app version, what happened and any relevant lines from `%LOCALAPPDATA%\NtfyBar\logs\ntfybar.log`.
