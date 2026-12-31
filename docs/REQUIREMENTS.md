# Requirements

Read when planning a feature or checking what FreeHold is meant to do.

What FreeHold must do and why, across the server and the mobile apps. How it is built belongs in `ARCHITECTURE.md` and `STANDARDS.md`. Items marked *(proposed)* have not been confirmed by the project owner.

## Purpose

People keep their phone's data on a server they or someone they trust runs, instead of with a cloud provider. Losing or replacing a phone, or moving between iPhone and Android, should not mean losing data.

## People

- **Admin:** runs the server and decides who may use it. An admin can also be a user.
- **User:** stores data on the server from one or more devices.

A server may hold a household or people who do not know each other. FreeHold makes no assumption about which.

## Data types

| Data | Default behaviour | Phase |
|---|---|---|
| Photos and videos | Backup | First |
| Contacts | Sync | First |
| Calendar | Sync | First |
| Other files | Backup | Later, as each platform allows |

Android may support more than iPhone. Each app supports what its platform permits.

- **Backup:** one way, device to server.
- **Sync:** changes go both ways between the server and the user's devices.

## Backup and sync

- **R1.** Photos, videos and files back up from device to server by default.
- **R2.** Users can change the behaviour per folder, for example to always sync one folder.
- **R3.** Contacts and calendars sync across all of a user's devices, including between iPhone and Android.
- **R4.** When a device connects, the user can pull contacts from the server and add contacts found only on the device to the server.
- **R5.** A user can restore their data to a new device.
- **R18.** When two devices change the same contact or calendar entry, the last one to sync wins. The version it replaced is kept in Recently deleted, for as long as other deleted items.
- **R19.** When a device first connects, identical contacts are merged automatically and the user reviews near matches.

## Deletes

- **R6.** Delete behaviour is configurable by the user. The default is always the least destructive option.
- **R7.** Deleting a photo, video or file on a device does not delete its backup by default.
- **R8.** Deleting a contact removes it from all of the user's devices by default. The server keeps a copy that can be restored.
- **R9.** Synced folders follow the contact rule by default.
- **R20.** Deleted items stay recoverable for 30 days by default. Users can change this.

## Users and storage

- **R21.** Anyone who can sign in through the server's identity provider may request access. The admin approves or declines.
- **R22.** Users have a storage limit by default: 10 GB in total and 1 GB per file. The admin can change it per user or for everyone, or turn it off.
- **R23.** When the disk or a user's limit is full, new uploads stop and the user and admin are told. Nothing is deleted to make room.
- **R24.** Removing a user blocks access at once. Their data is kept for a set time, then deleted.

## Administration

- **R27.** The server has a web interface where an admin runs it: approve or decline access requests, set storage limits, remove users, and see storage use and server health.
- **R28.** The admin interface shows how much users store, never their files, file names, contacts or calendars. *(proposed)*
- **R29.** Whoever sets up the server names the admin users in its settings, as many as they want. There is no default admin account and there are no default credentials.
- **R30.** By the end of the project, setup can install the tables into a fresh, empty database that the user chose. FreeHold publishes no database image.

## Web app

- **R32.** The server has a web app where users view, upload, download, delete and recover their photos, videos and files, view their contacts and calendar entries, and replace a contact with a changed file. Files are shown one folder at a time. Users make folders, and rename and move files and folders, as in a file system. A name already taken is asked about: replace, which moves the old one to Recently deleted, or keep both, numbered. Calendar entries are a backup and are not edited there. The admin interface (R27) is a page of it, shown to admins.
- **R33.** The web app decrypts in the browser with the user's private key, which is never sent to the server. A reload keeps the key; closing the tab or signing out drops it.

## Encryption and keys

- **R10.** Encryption is off unless the user turns it on, at onboarding or later. It cannot be turned off again. Turning it on for an account with data encrypts what the server already holds, one item at a time, without the phone uploading it again, and carries on after an interruption. An unencrypted copy is erased only once the encrypted one is safely stored.
- **R11.** The app can create the key pair, or the user can import their own.
- **R12.** With encryption on, the phone encrypts data before sending it and decrypts it after receiving it. The server cannot read it, and keeps no file names, dates, types, folders or checksums of the plain content: files get random names, with their details in an encrypted file beside them. The one time the server encrypts anything is when encryption is turned on for data it already holds, which needs only the public key.
- **R13.** Only the owner holds the private key. It is never sent to the server, not even encrypted, and FreeHold cannot recover it or the data it protects. The owner can replace their key: their device rewrites only the small header of each item, so nothing is uploaded again, and can cancel until it has finished.
- **R14.** The app tells users to back up their private key securely, and that losing it means losing access to their encrypted data.
- **R15.** The server may store the user's public key, so a phone can fetch it when pairing.
- **R16.** Before using a public key from the server, the phone checks that it matches the user's private key. Otherwise a dishonest or compromised server could supply its own key and read the data.
- **R17.** While encryption is off, the app states plainly that whoever runs the server can read the user's data.
- **R25.** To use another device, the user imports their backup of the private key.
- **R26.** Encrypted data uses the open `age` format, so users can decrypt it with standard tools, without FreeHold.
- **R31.** A user can rebuild their files, under their own names and folders, from the server's storage and their private key alone.

No outside expert has audited FreeHold's encryption. It is a free, open-source hobby project and no paid review is planned.

## Nice to have

Not part of the first release.

- Sending the private key directly from one phone to another.

## Not planned for now

- Server features that need to read content, such as thumbnails or search.

## Open questions

1. How long is a removed user's data kept before it is deleted? The server keeps it 30 days unless its settings say otherwise *(proposed)*.
2. Will the server ever create files for a user? If so, it could encrypt them with the user's public key.
