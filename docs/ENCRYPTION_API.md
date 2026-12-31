# Encryption and sync API, version 1

What the server does for encryption and sync, and what an app sends it. All paths are under /api/v1, bodies are JSON, binary values are base64 unless marked hex.

TERMS. "key" = the age recipient string (age1..., 62 chars), used directly as the key's id. "header" = an age file from its first byte through the newline ending the "--- mac" line; "payload" = everything after (nonce + chunks). "code" = 64 lowercase hex chars the app computes; the server only stores and returns it. Every encrypted thing the server accepts must be an age file with exactly one X25519 stanza, else 400 not_encrypted. Codes must cover only things that survive a key swap: thumbnail = file id + SHA-256 of payload; record = kind + id + editedAt (whole seconds) + SHA-256 of payload; delete = kind + id + editedAt. Exact byte layout is the app's choice. The server no longer changes editedAt.

ACCOUNT. GET /account keeps its fields; publicKey is the current (target) key; new "encryption": {state: "off"|"converting"|"signing"|"on"|"replacing"|"cancelling", previousKey|null, filesRemaining, thumbnailsRemaining, recordsRemaining, error|null ("server_storage_full"), failed:[{type:"file"|"thumbnail"|"record"|"replaced", id, kind|null, reason:"missing"|"corrupt"}]}. recordsRemaining counts replaced versions too.

UPLOAD (encrypted account). PUT /files/{id} with Content-Digest (of ciphertext), FreeHold-Key, FreeHold-Content-Tag (required), FreeHold-Info (base64 of the age-encrypted details, max 12288 bytes before base64), optional FreeHold-Group, FreeHold-Edit-Of, Upload-Offset. Sending Content-Disposition, FreeHold-Taken-At or FreeHold-Folder is 400 details_not_allowed; Content-Type omitted or application/octet-stream. Wrong key: 409 wrong_key with "currentKey". Plaintext upload: unchanged, plus optional FreeHold-Edit-Of.
Details JSON (inside FreeHold-Info): {"name","contentType","takenAt":"2026-12-29T18:20:00-05:00"|null,"folder":"Family/Scans"|null,"sha256":"<hex of the plaintext>","sizeBytes":<plaintext>,"editOf":"<original file id>"|null}. folder null means file it by takenAt. editOf repeats FreeHold-Edit-Of, so that a rebuild from the files alone can pair edits.

FILE LISTING (/files and /files/deleted). Item: {id, sizeBytes, sha256, uploadedAt, groupId, editOf, contentTag, hasThumbnail, deletedAt, eraseAt, key|null, info|null, name, contentType, takenAt, folder}. Encrypted items have key and info, and name/contentType/takenAt/folder are null. sizeBytes/sha256 are of the stored bytes. During conversion a listing is mixed, so go by each item's key. /files/folders is empty for encrypted accounts. GET /files/{id} adds header FreeHold-Key when encrypted.

EDITS. FreeHold-Edit-Of: <original file id> marks an upload as that file's edited version. Storing a newer edit moves the previous edit to Recently deleted; the original is never touched. Unknown original: 400 unknown_original.

THUMBNAILS. PUT /files/{id}/thumbnail on an encrypted file needs FreeHold-Key and FreeHold-Code; GET returns both. Body is the encrypted picture alone (no code inside). DELETE /files/{id}/thumbnail removes only the thumbnail (204, or 404 thumbnail_not_found), in any state; it lowers thumbnailsRemaining, and another can be uploaded afterwards. During a swap, a PUT with the new key and a code replaces a bad thumbnail by itself, without a DELETE first, and counts it as done. An item stored anew with the current key, or removed, leaves encryption.failed.

CONTACTS/EVENTS. PUT /sync/{kind}/{id}: {content, editedAt, baseVersion, key?, code?, contentSha256?} (key+code required when encrypted; content no longer carries "freeholdSigned"). contentSha256 is optional, on encrypted and unencrypted accounts alike: 64 lowercase hex characters, the SHA-256 of the content bytes before base64 (the age file, when encrypted), the same form the records come back with. Content that does not match it is not stored: 400 content_mismatch, send it again. Another form: 400 invalid_digest. It is a body field, not a Content-Digest header, which would cover the JSON around the content rather than the bytes that are stored. Clients should always send it. DELETE /sync/{kind}/{id}?editedAt&baseVersion, with headers FreeHold-Key and FreeHold-Code (delete code) when encrypted. Records returned: {id, version, editedAt, contentEditedAt, content, deletedAt, key, code, deleteCode, contentSha256}. contentSha256 is 64 lowercase hex characters: the SHA-256 of the content bytes (before base64) as they arrived, taken when they were stored and never when they are sent. It is there for unencrypted records, also in /replaced; it is null for an encrypted record (check its code) and for an erased one. A client that finds another hash asks again and keeps what it has. code covers contentEditedAt, the time the content was edited; a delete changes editedAt but not contentEditedAt. deleteCode covers editedAt and is null for a record that is not deleted. Everywhere a record is returned (change feed, unsigned, replacement items) it has contentEditedAt. Last to sync wins: 409 superseded and too_many_records are gone. When baseVersion isn't the current version (or is null for an existing record), the replaced version is kept: GET /sync/{kind}/replaced?after&limit -> {records:[{entryId,id,editedAt,replacedAt,eraseAt,content,key,code}], next}; DELETE /sync/{kind}/replaced/{entryId} erases it; restore = PUT its content as a new change. DELETE /sync/{kind}/deleted/{id} erases a deleted record for good (204, or 404). Both erases work during a swap. New refusal 507 user_limit_reached (records count in the one storage limit and usedBytes); 413 record_too_large above 10 MB (10,485,760 bytes of content as sent, so of the age file when encrypted).

TURN ON. Empty account: PUT /account/key {publicKey} -> 204, state on. With data: (1) for every file in both listings, PUT /files/content-tags {publicKey, tags:[{id, contentTag}]} (max 500) -> 204, tag computed from the listed sha256 and sizeBytes; (2) PUT /account/key -> 202, state converting; 409 content_tags_missing with "missing": n means tag the new ones and retry; a different key already set: 409 key_exists. While converting: encrypted uploads with the new key are accepted, plaintext gets 409 encryption_required, sync endpoints and thumbnails of unconverted files get 409 encryption_in_progress, downloads work. Incomplete uploads are discarded (HEAD returns 0). (3) state signing: the server made thumbnails and records it cannot code. GET /account/encryption/unsigned?limit -> {thumbnails:[{fileId,payloadSha256}], records:[{kind,id,editedAt,deleted,payloadSha256}], replaced:[{entryId,kind,id,editedAt,payloadSha256}]} (hex); records also have contentEditedAt, which is what code covers (also for a deleted one). GET takes after=<the "next" of the last answer> and answers "next" (null on the last page). PUT /account/encryption/codes {key, thumbnails:[{fileId,payloadSha256,code}], records:[{kind,id,payloadSha256,code,deleteCode?}], replaced:[{entryId,payloadSha256,code}]} -> 200 {skipped:[{type,id}]}. An item whose stored payload no longer has that hash is skipped. Repeat until GET is empty; state becomes on. APP RULE: sign only for a conversion this app started itself, and only once. A server could otherwise report "signing" at any time to have made-up content signed. PUT codes answers 409 not_signing when no codes are wanted or the key is another one. The replacement items answer 409 not_replacing when no replacement is under way. A record write that keeps colliding with others answers 409 busy; send it again. A missing or damaged item found while listing replacement items is named in encryption.failed. Sync stays 409 until then. Versions don't change, so don't expect records to reappear in the change feed.

REPLACE KEY (app must have the new key exported first, and keep the old until state is on). POST /account/key/replacement {publicKey} -> 202, state replacing (empty account: on at once); another replacement meanwhile: 409 replacement_in_progress; needs state on (else 409 encryption_not_on). Incomplete uploads are discarded. GET /account/key/replacement/items?limit&after returns what is still on previousKey, plus "next" (null on the last page) to pass as after: {files:[{id,sha256,header,info,contentTag}], thumbnails:[{fileId,header,payloadSha256,code}], records:[{kind,id,editedAt,contentEditedAt,deleted,header,payloadSha256,code,deleteCode}], replaced:[{entryId,kind,id,editedAt,contentEditedAt,header,payloadSha256,code}], next}. sha256 and payloadSha256 are hex. Phone: open each header with the old key, verify the old tag/code, re-lock the same file key to the new key, recompute tag/codes, and check the new header opens with the new key before sending. info is the whole re-locked details file. PUT same path {key: <new>, files:[{id,sha256,header,info,contentTag}], thumbnails:[{fileId,payloadSha256,headerSha256,header,code}], records:[{kind,id,payloadSha256,headerSha256,header,code,deleteCode?}], replaced:[{entryId,payloadSha256,headerSha256,header,code}]} -> {filesRemaining,thumbnailsRemaining,recordsRemaining,skipped:[{type,id}]}. sha256 (files: of the stored bytes), payloadSha256 and headerSha256 (of the header as given) are those from the GET. An item that no longer matches, or is no longer on previousKey, is skipped and left as it is. Repeats are harmless. Repeat until all remaining are zero; state becomes on. Meanwhile new uploads and record writes must use the new key, and downloads work (check each item's key). A second phone gets 409 wrong_key and needs the new key.

AN ITEM THAT FAILS ITS CHECK. The app never re-signs it and never deletes it by itself, since it may still be a readable photo. It tells the user, who can delete it for good (file: DELETE /files/{id} then DELETE /files/deleted/{id}; record: DELETE /sync/{kind}/{id} then DELETE /sync/{kind}/deleted/{id}; replaced: DELETE /sync/{kind}/replaced/{entryId}), which lowers the remaining count, or leave the swap unfinished and decide later.

CANCEL A SWAP (for a new key that is lost). The server keeps every old header, details file, content tag and code until state is on. DELETE /account/key/replacement -> 202 while replacing (else 409 not_replacing): state cancelling, publicKey is the old key again, and the server puts the old headers, details and codes back. Then state is on. Until then uploads and record writes use the old key, and the replacement endpoints answer 409. Items first stored with the new key cannot be converted without it: they are left as they are, still marked with that key. Items that were there before the swap and changed during it: one whose content was rewritten with the new key (a record's content, or a thumbnail) never gets its old header back, since that would not fit; it stays on the new key and is listed with the others. A record that was only deleted during the swap gets its old header and code back and is no longer deleted, since there is no delete code for the old key: it reappears, under a new version, and the user can delete it again. What was moved to the bin or restored during the swap stays where the user put it, with its old header back; what was erased, or a thumbnail that was removed, stays gone. {files:[{id,key}], records:[{kind,id,key}], replaced:[{entryId,kind,id,key}]} lists every item not on publicKey (a file whose thumbnail alone is on another key is listed under files). The app decides with the user what to do about them.

Also: a superseded photo edit goes to Recently deleted rather than being erased; a replaced record version is kept only when two devices changed it, not on every edit; thumbnails do not count towards the storage limit; a replacement can be cancelled until it finishes.


## Folders, renaming and moving

For the web app and the apps' "+" upload. Photo backup needs none of it. Encrypted and unencrypted accounts alike unless said.

THE TOP. A folder value of "/" is the top of the user's library: as FreeHold-Folder (percent-encoding it is fine), as "folder" in the details JSON, and in the calls below. Listings of an unencrypted account give "folder": "/" for a file there, and GET /files?folder=/ lists those files. No value, or null, still means "file it by takenAt". "/" is never part of a longer path.

UPLOAD IN PIECES. PUT /files/{id} takes an optional Upload-Length: the size in bytes of the whole file. The body is then the piece that starts at Upload-Offset (0 or absent for the first), and Content-Length is the piece's. Content-Digest and every other header describe the whole file and go with each piece. A piece that leaves the file incomplete answers 204 with Upload-Offset, how much the server now has; the last one answers 201 or 200 as an upload does. A piece that goes past Upload-Length: 400 invalid_offset. A wrong offset: 409 offset_mismatch with offsetBytes, as before. Without Upload-Length nothing changes.

RENAME OR MOVE A FILE. PUT /files/{id}/details. Unencrypted: {"name": "new.pdf", "folder": "Family/Scans"}; either may be left out to stay as it is, and "folder" may be "/". Encrypted: {"key": "age1...", "info": "<base64>"}, the whole new details file, at most 12288 bytes, with the new name and folder and the same sha256, sizeBytes, contentType, takenAt and editOf. 200 with the listing item. Errors: 404 file_not_found (also for one in Recently deleted), 400 invalid_name, invalid_folder, invalid_info, not_encrypted or details_not_allowed, 409 folder_unavailable, encryption_required, wrong_key, encryption_in_progress (while converting, replacing or cancelling) or busy (it changed meanwhile: read it again). The files of one item (Live Photo, edits) are moved one call each. There is no call for a whole folder: move its files one by one, then its stored folders.

DUPLICATE NAMES AND REPLACING. The server refuses no name. The app compares names in the target folder ignoring case, and asks. "Keep both" sends the name "report (1).pdf": (1) first, then the next free number. "Replace" uploads the new file under a new id and, once it is stored, DELETE /files/{id} moves the old one to Recently deleted.

STORED FOLDERS. A folder with a file in it exists by itself. A folder the user creates is stored as well, so that it stays while empty.
- GET /folders -> {"folders": [{"id", "path": "Family/Scans"|null, "key": "age1..."|null, "info": "<base64>"|null}]}. Unencrypted entries have path; encrypted ones key and info. During a conversion the list is mixed, so go by each entry's key.
- PUT /folders/{id} (id chosen by the client) creates or changes one, which is how one is renamed or moved. Unencrypted: {"path"}. Encrypted: {"key", "info"}, an age file, at most 12288 bytes, of {"path": "Family/Scans"}. 204. Errors: 400 invalid_folder, invalid_info, not_encrypted or details_not_allowed, 409 encryption_required, wrong_key, encryption_in_progress or too_many_folders (10000).
- DELETE /folders/{id} -> 204, or 404 folder_not_found. It removes the stored folder only, never a file. To delete a folder, delete its files (they go to Recently deleted), then its stored folder and those below it.
- GET /files/folders of an unencrypted account includes the stored folders and those above them.
- Two entries may name one path, so go by the path and delete them all.

FOLDERS AND KEYS. Turning encryption on, the server seals the stored folder names itself. Replacing a key, the app re-locks them:
- POST /account/key/replacement takes "folders": true from an app that does. Without it, and with encrypted stored folders, it is refused with 409 app_update_needed and nothing changes.
- GET /account and PUT .../replacement/items answer "foldersRemaining".
- GET /account/key/replacement/items also returns "folders": [{"id", "info", "sha256"}]: info is the whole stored age file, sha256 (hex) is of it. Open its header with the old key, re-lock the same file key to the new key, and check that it opens.
- PUT /account/key/replacement/items takes "folders": [{"id", "sha256", "info"}]: the sha256 from the GET and the new info. An entry that no longer matches is skipped ({"type": "folder", "id"}).
- GET /account/key/others lists "folders": [{"id", "key"}], and encryption.failed may name one with type "folder". Delete it with DELETE /folders/{id}.
- Cancelling puts the old names back.

---

Everything below is for whoever writes tests. It is the design the server is being built to, and it changes with the code. Changes to the API above are made in this file first.

## On disk

Paths are relative to the storage root. `<user>` is the user's numeric id. `<name>` is 32 random hex characters and `<xx>` its first two.

| Account | Files | Contacts and events, replaced versions included |
|---|---|---|
| Plain | `library/<user>/<folder>/<file name>`, where `<folder>` is the user's own or `YYYY/MM` or `Undated`, as today | `records/<user>/<contacts or events>/<name>.json` |
| Encrypted | `library/<user>/<xx>/<name>.age` and `library/<user>/<xx>/<name>.info.age` | `records/<user>/<contacts or events>/<name>.age` |

- Thumbnails of both: `thumbnails/<xx>/<name>`, with a new `<name>` each time one is stored or rewritten.
- Stored folders: `folders/<user>/<id>.json`, holding `{"path"}`, or `{"key", "info"}` when encrypted, where `info` is the age file in base64.
- Uploads still arriving: `incoming/`. `erased/` holds only empty markers.
- The details file is the age encryption of the details JSON above.
- A record file holds exactly the record's content: the app's JSON, or the age file of it.
- After a conversion, no folder with an old name is left in the user's library.

## Tables

As in `database/schema.sql` and `sqlite-schema.sql`. "New" or "gone" is compared with the tables before encryption could be turned on later.

| Table | Columns |
|---|---|
| `users` | new: `previous_key` (set only while replacing), `encryption_state` (`off`, `converting`, `signing`, `on`, `replacing`, `cancelling`). `public_key` is the current key |
| `files` | gone: `encrypted`. New: `encryption_key` (of the stored bytes, null for plain), `content_tag_key`, `edit_of`, `thumbnail_id`, `thumbnail_key`, `thumbnail_code`, `thumbnail_payload_sha256`, `replaced_path`, `replaced_thumbnail_id`. For an encrypted file `name` is empty, `content_type` is `application/octet-stream`, `taken_at` is null, and `size_bytes` and `sha256` are of the stored bytes |
| `records` | gone: `content`. New: `content_edited_at`, `content_id`, `size_bytes`, `encryption_key`, `code`, `delete_code`, `payload_sha256`, `replaced_content_id` |
| `record_versions` | new: `user_id`, `public_id` (the entryId), `kind`, `record_id`, `edited_at`, `replaced_at`, `content_id`, `size_bytes`, `encryption_key`, `code`, `payload_sha256`, `erased_at`, `replaced_content_id` |

## Picking up after a crash

Every change of stored bytes, in a conversion, a swap or a cancel, is made the same way:

1. Write the new copy. Its name is worked out from the item and the key, so doing it again writes over it.
2. Flush the new file and its folder to disk.
3. In one database update, point the row at the new copy and note the old one in its `replaced_...` column.
4. Delete the old copy, then clear the column.

A crash before step 3 leaves the old copy in use. A crash after it leaves a noted old copy, which the server deletes when it next runs. Whether an item is done is read from its key, so nothing keeps a separate list of progress.

- **Conversion** runs in a background task. After a restart it carries on with whatever still has no key. It erases what is due to be erased first, and clears the old details from erased rows too. An item erased while it is being converted loses both copies. The SHA-256 of the plaintext is checked while it is encrypted: if it differs, the plaintext is kept and the item is reported as `corrupt`. A file that is not there is reported as `missing`. The others are converted all the same, and the state stays `converting` until the failed ones are fixed or deleted.
- **A swap** keeps what it replaces in `previous/<user>/`, written and flushed before the row changes, and removes it when the state is `on`. **Cancel** works from there, also after a restart.
- **Signing and swapping** are driven by the app. Sending the same codes or headers again is harmless.
- **A full disk** stops a conversion where it is. `encryption.error` says so, and it carries on when there is room.
- **At startup** the server removes its own unfinished temporary files. Any other file that no row accounts for is logged and kept.

## Rebuilding from the files

The rebuild script cannot tell items in Recently deleted from live ones, and says so.

## What is not wiped

After a conversion no row, log line or temporary file that the server keeps holds the old name or the plaintext SHA-256. Deleted data is not overwritten, though: traces can remain in free disk blocks, a database's free pages and logs, and in backups and snapshots made earlier.
