# TIYA POS Cloud Backup — Provider Contract (Foundation Only)

**Status:** Architecture decision for a later software update. This document does not add a cloud provider, network dependency, credential flow, background uploader, or Google Drive UI to the current release.

## Product decision

- Keep the current SQLite backup and restore path local-first and fully usable offline.
- Prepare a provider-neutral boundary so Google Drive can be added in a later update without rewriting backup creation or restore validation.
- Do not expose cloud settings, sign-in, upload status, or cloud restore controls in the current UI.
- Google Drive is the first planned provider, not a dependency of the backup core.

## Responsibility boundaries

1. **Backup core (existing):** create a consistent SQLite snapshot, validate integrity and TIYA POS schema, write the versioned manifest, and support restore.
2. **Destination provider (future):** transfer an already-created backup artifact and its manifest; it must not create or modify SQLite snapshots.
3. **Transfer queue (future):** persist pending transfer metadata locally, retry after connectivity returns, and make retries idempotent.
4. **Credential protection (future):** perform OAuth authorization and protect refresh/access tokens using Windows-protected credential storage. Never request or store a Google account password.
5. **Restore coordinator (existing core + future download):** download to a temporary local staging path, verify checksum and manifest, run the existing database validation, then use the established guarded restore flow.

## Minimal provider contract for the implementation phase

The future adapter should expose only the operations required by the first Google Drive release:

- Upload a completed local backup artifact and its manifest.
- Download a selected remote artifact to a caller-provided staging path.
- List remote backup metadata needed for selection and retention.
- Delete a remote artifact only after retention policy explicitly authorizes it.
- Report stable provider identifiers and transfer outcomes; never leak OAuth tokens into logs or audit details.

Provider-specific SDK types must remain inside the adapter. The backup core and UI must depend on provider-neutral contracts, not Google Drive SDK classes.

## Transfer and integrity rules

- Local backup creation must complete and pass validation before any upload is queued.
- Internet outage, expired authorization, throttling, or provider downtime must never block local sales, local backup, or local restore.
- Queue retries use a stable artifact identity and bounded backoff; repeated retries must not create duplicate remote backups.
- Transfer success is not considered verified until remote metadata and expected size/checksum are confirmed. Where practical, verify by downloading to a temporary file and comparing the cryptographic checksum.
- Keep the database file and manifest associated as one logical backup set. A partial upload must remain incomplete and must not be offered for restore.
- Do not apply remote retention deletion until the replacement backup has been verified remotely.
- Cloud restore must stage and validate the downloaded artifact before touching the live database; preserve the existing emergency-snapshot-before-restore safeguard.

## Security and key management

- Use OAuth authorization with the minimum Google Drive scopes required for application-created backup files.
- Store tokens only in OS-protected credential storage; exclude them from SQLite settings JSON, manifests, logs, audit records, and ordinary backups.
- Encrypt backup contents client-side before cloud transfer using an authenticated, versioned format. Define and test key creation, secure local storage, recovery, and rotation before enabling uploads. Never upload the decryption key beside the encrypted backup.
- If a key cannot be recovered, clearly report that the remote backup cannot be restored; do not silently fall back to unencrypted upload.
- Redact account identifiers and provider errors where they may contain sensitive data.

## Delivery sequence

1. **Current update:** record this provider-neutral contract only; retain the existing local implementation and UI unchanged.
2. **Later update A:** introduce and test the provider interface plus a local adapter, preserving current behavior.
3. **Later update B:** add secure OAuth/token storage and Google Drive upload/download with offline queue and retry.
4. **Later update C:** add manager-only cloud settings/status and remote restore UI, then test upload, interruption, retry, checksum mismatch, authorization expiry, retention, and restore end-to-end.

## Explicit non-goals for the current release

No Google API package, OAuth consent screen, account linking, network calls, cloud queue, cloud retention, cloud UI, or cloud restore behavior is to be added as part of this foundation change.
