# Message format

How the NtfyBar apps for Windows and macOS put text, pictures and files on an [ntfy](https://ntfy.sh)
topic, and how they read them. Other senders can do the same. One format,
so each receiver has one code path. Examples use `https://ntfy.example` and `example-topic`.

## 1. Sending

| Payload | Request | Fields | Notes |
|---|---|---|---|
| Text ≤ 4000 bytes (UTF-8) | `POST <server>/` with a JSON body | `topic`, `message`, `priority` plus optional `title`, `tags`, `actions` | `actions` = `[{"action":"copy","label":"Copy","value":<text>}]` only when the text is ≤ 2000 bytes (gives the phone a one-tap Copy button). JSON keeps any Unicode intact. |
| Text > 4000 bytes | `PUT <server>/<topic>`, body = the UTF-8 bytes | query `filename=clip.txt`, `title`, `tags`, `message=<first 80 characters>…` | The explicit `filename` makes the server store it as an attachment, byte-exact (the plain-text path trims whitespace). |
| File | `PUT <server>/<topic>`, body = the file | query `filename=<name>`, `title`, `tags`, `message=<name>` | One message per file (ntfy: one attachment per message). |
| Image from the clipboard | as File, `filename=clip.png` | | Receivers paste it as a picture. |

- For PUT, `title`, `tags`, `filename` and `message` go in the **query string**, URL-encoded UTF-8.
  Priority goes in the `X-Priority` header (1–5, default 3). For POST, priority and tags are
  JSON fields, and tags are an array.
- Auth: `Authorization: Basic base64(user:pass)` or `Authorization: Bearer <token>`. The Windows
  client refuses redirects.
- `tags` = `<sender-tag>[,extra tags]`. The **first tag is the sender id**, e.g. `ntfybar-win`,
  `ntfybar-mac`. A sender that cannot tag (the ntfy phone app's Share) sends no tags; receivers
  never need a tag to handle a message. Do not use emoji shortcode names as sender tags such as `phone`.
- `title` defaults to the device name. For files, `message` = the file name, so the notification
  reads "Laptop: photo.jpg" instead of the server's generic text.
- Limits, checked before anything is uploaded: at most 20 files per send, at most 100 MiB per file.
- Text is sent with LF line endings (senders convert CRLF first), so the byte limits count LF.
- PUT sends the raw payload. Text has no added footer in either request.

Errors a sender should name: 401/403 "not allowed on this topic", 413 "too large", 429 "rate
limited", no connection "server unreachable".

## 2. Receiving

Subscribe with one stream per server: `GET <server>/<t1,t2,…>/json?since=<last message time>`.
Omit `since` when there is no saved position.
Expect a `keepalive` about every 45 s; treat 90 s of silence as a dead connection and reconnect
with exponential backoff (1 s doubling, capped at 60 s before up to 10% jitter). On 401/403 or a
redirect, stop automatic backoff. Saving settings starts a new attempt. Manual reconnect, wake
and network changes can retry a stopped stream up to 5 times per 10 minutes.
`since` returns messages with time ≥ the given second, so drop ids already seen at that second.

Classify each message:

| Kind | Rule | Receiver action |
|---|---|---|
| Text | no `attachment` | copy `message` as text |
| Text attachment | **treat-as-text rule**: `attachment.type` starts with `text/plain`, `attachment.size` is known and between 0 and 1 MiB, `attachment.name` is exactly `clip.txt` or `attachment.txt` | download, decode UTF-8, handle as text |
| Image | `attachment.type` starts with `image/` | download, copy as a picture if Windows can decode it, otherwise copy as a file |
| File | any other attachment (including other `.txt` files) | download to the downloads folder, offer to copy/open |
| Expired | `attachment.expires` < now | nothing to download: say "attachment expired" (a download that returns 404 or 410 means the same) |

Copying, downloading and notifying follow the topic settings.

`attachment.txt` is what the server names a long text it received without a file name (for
example from the phone's Share sheet); `clip.txt` is what senders of this format use.

Downloads: only `http`/`https` URLs; send the server's credentials only when the attachment URL has
the same scheme, host and port as the server; sanitize the file name for the local file system;
never overwrite (`name (2).ext`); skip files over 100 MiB and text attachments over 1 MiB.

## 3. Live, missed and own messages

- **Catch-up**: a message whose `time` is earlier than the stream's `open` event was cached by the
  server while the receiver was away. Both times come from the server clock.
- **Freshness window**: a catch-up message at most 300 s old when it arrives is treated as live
  ("copied on the phone, then opened the laptop").
- Older catch-up messages are **missed**: list them and show one summary per topic if notifications
  are allowed. If the user enabled "process missed messages" for that topic, handle them as live.
- **Own echo**: a receiver also gets what it sent. It is recognised by either
  1. the message id returned by the publish request. Write down what is sent before the upload starts and keep it for a
     week, so that a restart, a crash or a night offline does not turn it into a new message. While the id is unknown, the
     same title and text, sent at the same time and with our tags, stand in for it, or
  2. the first tag being the receiver's own sender tag (another device with the same tag counts as this one, so give each its own).

  An own echo is kept in history as read and triggers nothing.
- **No loops by construction**: senders publish only on an explicit user action (button, hotkey,
  share, menu), never because the clipboard changed.

## 4. Security notes

- The topic name is a capability: keep it out of logs, screenshots and public files.
- Attachment URLs (`/file/<id>`) may be downloadable without credentials on some server versions;
  they are random and expire (3 h by default), but treat them as secrets and do not send secrets as
  files.
