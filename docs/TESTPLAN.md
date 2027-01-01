# Windows 11 smoke test

Allow 20 minutes after setup. Use a fresh test profile, an unpacked x64 build, and a disposable topic on an ntfy server you can read and publish to. Have a second topic on the same server, a second client to send and receive, and two small files, one a PNG. Use a server that requires sign-in for the wrong-password check. Run the app as a regular user and allow its Windows notifications.

## First run (2 min)

1. Start `NtfyBar.exe`, handle SmartScreen if prompted, then click **Set Up Later** in Welcome. Expect no NtfyBar entry in Task Manager's startup apps and a bell in the tray or its overflow. Click it and expect **Set Up NtfyBar**.
2. Open setup again. Enter the server, sign-in and topic, then click **Connect** and **Done**. Expect the ready screen, followed by a connected status at the bell. In **Settings › Topics**, expect the new topic to copy and download nothing. Turn on **Copy the message to the clipboard**, **Download attachments** and **Copy the downloaded attachment to the clipboard**, record **Send clipboard to this topic**, and save. Start the exe again and expect the existing panel to open with one tray icon.

## Receiving (3 min)

3. Send two lines of text from the second client. Expect an unread count on the bell, or a dot if the icon is too small, and a new panel row. Paste into Notepad and expect both lines.
4. Send a PNG and paste into Paint. Expect a picture. Send another small file and paste into a different Explorer folder. Expect a copy of the file there and both originals in **Open Downloads**.
5. Quit from the tray menu, send another text from the second client, and start the app within five minutes. Expect the earlier history and the new text to appear once each. Expect the new text on the clipboard.

## Panel (3 min)

6. Send two more messages with different titles. Open the bell, select **Unread**, and open one row. Expect it to stay expanded as the unread count drops. Collapse it and expect it to leave the list. Switch to **All** and mark it unread again.
7. Search for one title, mark the result read, then undo. Expect the other message's unread state to stay the same. Delete the result and undo. Expect the same row back.
8. Mute the topic from a row menu and send text to it. Expect the message in the panel and on the clipboard without an incoming notification. Unmute, then pause from the panel menu and repeat. Expect a pause banner and the same delivery. Click **Resume**.

## History and tray

- Send more than 50 made-up messages. Scroll the panel to load older pages. Use **Mark Older as Read** and **Undo**. Leave one topic out of the panel and confirm its messages still show in History.
- Use **Show in History** on a panel row. Expect the topic and message to be selected. Double-click the row, then use keyboard navigation and Enter. Expect the same pop-up. With Narrator, listen for the topic, priority, unread state and message.
- With a search typed, use **Clear…** for one test topic. Check that the prompt says it deletes the whole topic on this PC and the other topic survives. Repeat with **All topics** and check the prompt says every topic. Cancel this second clear.
- Swap the clicks in **Settings › General**. Check both tray buttons, the tooltip, **Recent** with eight entries and their **Copy** and **Open** actions, and **Dismiss All Pop-ups**. Check the unread number at 100%, 150% and 200% scale and an urgent unread message.

## Notifications (2 min)

9. Send text with an HTTP or HTTPS click link. Replace the clipboard text, then click the notification's **Copy** button and paste into Notepad. Expect the received text. Use **Open** on a fresh link notification and expect the browser. Click another link notification itself and expect the browser and a read message. Click one without a link and expect its pop-up. Send a message with low priority and expect a notification without a sound.
10. Send a file and use **Open folder** on its notification. Expect Explorer with the saved file selected. Send one more file after the previous burst has ended, then use **Open** and expect its default app. Send a file named `test.html` and use **Open**. Expect Explorer with the file selected and no browser.

- Drag a pop-up to a second screen, then snooze one unread message from the group and confirm it comes back in the same style and without sound if it is still unread and alerts are on.

## Sending (3 min)

11. Copy text and press the topic's **Send clipboard to this topic** shortcut. Expect it on the second client and a read entry marked sent in the PC panel.
12. In **Publish**, enter a title, comma-separated tags and a message, choose a priority, and drop in a small file. Press **Ctrl+Enter**. Expect the second client to receive the message first and the file separately. Expect the message and file list to clear on success.
13. Enable **Send to** in **Settings › General**, then use **Show more options › Send to › NtfyBar** in Explorer. Expect Publish with the file ready for review. Leave that draft open and run `ntfybar compose --topic "<label>" --text "another draft"`. Expect a busy refusal and the original draft intact. Finish the draft, then run `ntfybar --topic "<label>" --send "test file.txt"` with permission off. Expect Publish to open, exit 1 and no message sent. After granting **Commands may send to it** and saving the topic, repeat and expect the file on the second client with exit 0.

- In a partial-send test, let the text and one file go out, then refuse the next file. Expect only the refused file and any later files in Publish. Allow the upload and retry. Check that the receiver gets each part once.

## Settings (2 min)

14. In **General**, change the download folder and toggle the Explorer entry off. Expect the new folder after reopening Settings and the entry gone from Explorer. Restore both.
15. In **Topics**, try saving a topic name with a space, then correct it to the second test topic and save. Expect the invalid name to be rejected and the corrected topic to remain after switching pages. Send to both topics from the second client and expect the panel's topic picker to show only the selected topic.
16. In **Servers**, leave the saved password or token box blank and click **Test Connection**. Expect success and the secret to stay hidden. Change the address to a second server with **No sign-in**, do not save, and test again. Expect one request for `/v1/account` in that server's log and no topic name. Open **About** and expect the app version and source and issue links.

- Give a topic different plans at priority 3 and 5. Repeat the test at both priorities. Expect the selected alert and sound locally, and no network, clipboard, download or command activity. Send an actual priority 5 message with a plan sound and check that the Windows notification does not play its own sound.
- Assign the same global shortcut to two topics. Check that Settings names the conflict and the latter shortcut does not register. Record a replacement and check that old shortcuts do not fire while recording. Try copy latest, PowerShell command output and send clipboard on their topics.
- In a throwaway profile, make `config.json` and `rules.json` invalid. Check that reload keeps the bad files. Save from Settings and confirm the repaired file works and the old bytes are saved in its `.invalid` backup.

- In **Settings › General › Updates**, choose **Never** for the new-version pop-up and confirm a found version still appears in Settings and the tray menu.

## Failures (3 min)

17. Disconnect the test PC from the network. Expect a reconnecting banner once the connection drops. Try a short text send and expect a failure. Restore the connection and click **Try Now** if still reconnecting. Expect a connected status and delivery of a new message.
18. Enter a wrong password or token in **Servers** and test it. Expect sign-in to be refused. Save it, then expect a sign-in banner in the panel. Restore the correct secret and save. Expect the connection to recover.
19. Put the PC to sleep and wake it. Send a new message from the second client after wake. Expect it in the panel once.

- Run a harmless command which starts a child and waits. Confirm the updater reports a running command. Quit once with a short command and once with a command that runs past eight seconds. Check the short command finishes and the longer process tree ends.

## Look (2 min)

20. At 100% and again at 150% display scale, open the panel, History, Settings and Publish in both light and dark mode. Expect readable text and usable buttons. Scroll in a short Topics editor and check that Save stays accessible.
21. Send and expand a Hebrew title and message with numbers and a link. Paste Hebrew into Publish as well. Expect legible right-to-left text, numbers in order and no overlap with buttons.

## Unsaved work, rules and history (4 min)

- Write a message in Publish, change a topic's label without saving and start a bug report. Quit from the tray menu and start the app. Expect all three back, not sent and not saved. Type a new password in **Servers** without saving and quit again. Expect the app to ask for it on Save.
- Remove the only topic of a rule and turn the rule on again. Expect "Choose its topics" in the list and no effect on messages of other topics until you choose one.
- Quit, replace the content of `recent.dat` in a test profile with a few letters and start. Expect a notification and a line in History that name the kept file.

## What automated tests cover

- **First run and Settings (2, 15, 16)** use simulated server replies to check setup, validation, saving, draft retention, hidden secrets and connection test results.
- **Receiving and the panel (3–8, 15)** cover stream replay and duplicate handling, the five-minute rule, attachment handling, stored history and read state, filters, read and delete with Undo, and pause and mute banners. The tests also cover older cached messages and expired attachments without waiting.
- **Sending and failures (11–13, 17–19)** cover hotkey parsing, file arguments, message and file requests, own sends, Publish draft retention on failure, reconnect logic and connection banners.
- **History and tray** cover durable paging, mark-older and Undo, revealing a row, clearing by topic, shortcut conflicts, click assignments and menu contents with invented messages.
- **System (12, 19)** covers files dropped on Publish, a new stream at once after waking, and messages saved when Windows ends the app. Real sleep and a real sign-out still need the PC.

Use the PC checks for the parts that need Windows or an actual server, including tray and Explorer integration, notification clicks, clipboard paste, DPAPI, sleep and wake, and visual layout. For a failure, record the check number, app version, what happened and any relevant lines from `%LOCALAPPDATA%\NtfyBar\logs\ntfybar.log`.


## Plugins

- On a fresh config, all five bundled plugins ask for consent. Check that no `NtfyBar.exe --plugin-host` process runs before a consented plugin is used.
- Enable JSON Fields, Repeat & Burst and Extract. Use invented messages to match JSON, count earlier messages, copy a code and open a link. Switch off a permission and repeat. Check that another topic's history needs both history and topics access.
- Pick Alert Card and ACK Button in Topics › Popup › Style. Verify the selected position, timer and native buttons. Click ACK and verify one reply. Snooze an alert and inspect the publish delay, priority and tag. Verify that revoking access before a button click prevents the old card from acting.
- Install from Available after Refresh. Cancel the first consent, then approve it. Try a bad checksum, a changed permission list, an HTTP source, a duplicate ID and a Windows device or alternate-stream file name. Check that a failed update leaves the installed version usable.
- Add a local test folder. Edit its script and reload. Send three messages to a rule with a loop and confirm that Settings reports the plugin switched off. Send more messages to another topic and check the UI responds and its effects stay in order.
- With an active worker, quit NtfyBar and confirm both processes exit. Repeat with an installer update while an evaluation is in flight. Setup waits for every process running the installed executable before replacing it.
- The Core subprocess tests run on macOS and Windows. Windows CI also launches the actual `--plugin-host` entry point and checks the Job Object's assignment, commit limit, process limit, UI flags and kill-on-close behavior. A probe in the same AppContainer must be refused user files, writes to the program folder, a local network port, the app's pipe and other processes. The host test also runs against a published copy in the user's Programs folder.
