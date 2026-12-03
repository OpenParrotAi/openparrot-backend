# Backup And Restore

Back up the four PostgreSQL databases, `.env`, `data/`, `workspace/`, `agent-workspaces/`, `route-data/`, private, public, active and retirement JWT state, scenario policy, and runtime certificates as one recovery set. Keep the Data Protection key ring and Settings wrapping material consistent with the saved data. Cloud ACME storage and private offline CA keys are excluded; public certificates are reissued and offline authorities are retained separately.

1. Install `bash`, `flock`, and [restic](https://restic.net/) on the Docker host.
2. Create the backup configuration and initialize the repository:

   First change to the deployment bundle directory containing `openparrot` and
   the scenario directories. Keep and edit an existing `openparrot-backup.env`
   instead of overwriting it with the template. For `cloud-namecheap`, run the
   copy command only if this file does not exist yet:

   ```bash
   cp common/operations/openparrot-backup.env.example cloud-namecheap/openparrot-backup.env
   chmod 600 cloud-namecheap/openparrot-backup.env
   ```

   Fish:

   ```fish
   bash -c 'cp common/operations/openparrot-backup.env.example cloud-namecheap/openparrot-backup.env
   chmod 600 cloud-namecheap/openparrot-backup.env'
   ```

   Set `RESTIC_REPOSITORY` to your actual off-host repository
   and provide a strong `RESTIC_PASSWORD`. Replace the example values. For S3,
   also configure the required `AWS_*` credentials. Write literal `KEY=value`
   lines without shell quotes or commands. Retain repository access and the
   password securely for recovery.

   For a local or mounted backup destination, always use an **absolute path**,
   for example `RESTIC_REPOSITORY=/mnt/backup/openparrot-restic`. Relative local
   paths such as `../openparrot-backups/openparrot` depend on the current working
   directory: `restic init` inside the scenario directory and
   `./openparrot ... backup` inside the bundle directory would address different
   repositories. Also use absolute local paths for `RESTIC_PASSWORD_FILE` and
   `RESTIC_REPOSITORY_FILE` if these settings are used. A directory on the same
   server disk does not replace an off-host backup.

   **Restic does not read this file automatically.** A direct `restic init`
   needs the configuration in its process environment; without a repository,
   it reports `Please specify repository location`. Later,
   `./openparrot <scenario> backup` loads the file through the deployment tool.
   See also the [Restic repository setup guide](https://restic.readthedocs.io/en/stable/030_preparing_a_new_repo.html).

   Now change to the scenario directory. If you are already in
   `~/openparrotai/cloud-namecheap`, omit the following `cd` command:

   ```bash
   cd cloud-namecheap
   ```

   Fish:

   ```fish
   bash -c 'cd cloud-namecheap'
   ```

   Run this complete block there in **Bash**; when using Fish, start `bash`
   first. It passes allowed variables without executing file contents. The
   additional process environment applies only inside the parentheses:

   ```bash
   (
     while IFS= read -r backup_line || [ -n "$backup_line" ]; do
       case "$backup_line" in ''|\#*) continue ;; esac
       if [[ ! "$backup_line" =~ ^(RESTIC_|AWS_|OPENPARROT_BACKUP_)[A-Za-z0-9_]+= ]]; then
         printf '%s\n' 'Invalid line in openparrot-backup.env; use KEY=value without shell quotes.' >&2
         exit 1
       fi
       export "$backup_line"
     done < openparrot-backup.env || exit 1
     : "${RESTIC_REPOSITORY:?RESTIC_REPOSITORY is missing from the backup configuration}"
     restic init
   )
   ```

   Fish:

   ```fish
   bash -c '(
     while IFS= read -r backup_line || [ -n "$backup_line" ]; do
       case "$backup_line" in '"'"''"'"'|\#*) continue ;; esac
       if [[ ! "$backup_line" =~ ^(RESTIC_|AWS_|OPENPARROT_BACKUP_)[A-Za-z0-9_]+= ]]; then
         printf '"'"'%s\n'"'"' '"'"'Invalid line in openparrot-backup.env; use KEY=value without shell quotes.'"'"' >&2
         exit 1
       fi
       export "$backup_line"
     done < openparrot-backup.env || exit 1
     : "${RESTIC_REPOSITORY:?RESTIC_REPOSITORY is missing from the backup configuration}"
     restic init
   )'
   ```

   Initialize only a **new** repository. Reuse an already initialized repository;
   a message saying it already exists is not a reason to delete it. After
   successful setup, use `cd ..` to return to the bundle directory and continue
   with step 3.
3. Run `./openparrot <scenario> backup` manually before scheduling it. The helper stops application writers, streams the four database dumps, configuration, runtime keys and application data directly to Restic, verifies the dumps, and restarts only services that were running before the backup. Its mode-0700 staging directory contains only bounded metadata and an allowlisted, checksum-bearing topology manifest; environment and private-key contents are sent directly to encrypted Restic and are never copied into staging.
4. Schedule that same helper command with systemd or the host scheduler. Protect the backup environment file with mode `600`.

## Repository not found

If Restic reports `unable to open config file` or `Is there a repository at the
following location?`, first verify that the configured repository is the
already initialized destination. For example, initializing from
`/root/openparrotai/cloud-namecheap` with
`RESTIC_REPOSITORY=../openparrot-backups/openparrot` creates it at
`/root/openparrotai/openparrot-backups/openparrot`. Running the backup from
`/root/openparrotai` with the same relative value instead looks under
`/root/openparrot-backups/openparrot`.

For this example, check both possible local configuration files:

```bash
ls -l /root/openparrotai/openparrot-backups/openparrot/config /root/openparrot-backups/openparrot/config
```

Fish:

```fish
bash -c 'ls -l /root/openparrotai/openparrot-backups/openparrot/config /root/openparrot-backups/openparrot/config'
```

Set the absolute path of the actually initialized repository in
`cloud-namecheap/openparrot-backup.env`. Do not initialize or delete a different
repository as an attempted repair. Adjust these example paths for another user
or installation directory.

After a failed backup command has finished, run
`./openparrot cloud-namecheap status` from the bundle directory. The current
helper attempts to restart previously running services it stopped, including
after errors; verify the outcome. If required services remain stopped, start
the configured scenario with `./openparrot cloud-namecheap up` before retrying
the backup.

## Verify recovery

The guided update assistant supplies a unique `OPENPARROT_BACKUP_SET_ID` and leaves application writers stopped after successful backup. Every related snapshot receives `backup-set-<id>` and `openparrot-update-protected` tags, is checked with `restic check --read-data`, and is retained by the helper's routine retention pass. Keep that set until the update has been accepted and release it only through an explicit retention decision.

For a restore drill, restore the latest recovery set on an isolated disposable host. Start a fresh PostgreSQL 18 volume, restore each supported database, and restore file streams only to their allowlisted destinations. Generate a new internal CA or retrieve it from the separate offline trust ceremony, then run `issue-internal-leaves.sh` to reissue every service leaf certificate. Verify health, administrator login, protected Settings values, workspaces, attachments, and one complete message run.

Never perform a restore drill over the live deployment. Encrypted OpenParrot backups contain runtime private service keys, `.env` secrets, and JWT material, so repository credentials and restored files require the same protection as production. Keep private offline CA keys under their separate recovery procedure, or establish a new trust root and reissue leaves after restore.

## PostgreSQL Major Version Upgrades

OpenParrot 0.9.0 restore targets must run PostgreSQL 18. OpenParrot 2.0 database dumps are not accepted; create a fresh 0.9.0 installation instead.

Before updating an internal 2.1.0 installation on PostgreSQL 18 to 0.9.0, use the deployment update assistant so it creates and verifies a recovery set. Keep that recovery set until the updated stack and data have been checked.

For a 0.9.0-to-0.9.0 recovery:

1. Verify that the restic snapshot contains all four custom-format 0.9.0 dumps, then restore that snapshot to an isolated staging directory.
2. Stop the deployment with `./openparrot <scenario> down`. Keep the verified restic snapshot and, if additional rollback assurance is required, retain an offline copy of the old `openparrotai-postgres-data` volume until the upgrade is accepted.
3. Start only the pinned PostgreSQL 18 service with `./openparrot <scenario> up openparrotai-postgres` against a fresh volume.
4. Restore each staged dump into its matching empty database while the application services remain stopped:

   ```bash
   for database in openparrot_identity openparrot_session openparrot_settings openparrot_route; do
     docker exec -i openparrotai-postgres \
       pg_restore -U openparrot -d "$database" --clean --if-exists --no-owner \
       < "/path/to/restored-snapshot/postgres/$database.dump"
   done
   ```

   Fish:

   ```fish
   for database in openparrot_identity openparrot_session openparrot_settings openparrot_route
     docker exec -i openparrotai-postgres \
       pg_restore -U openparrot -d "$database" --clean --if-exists --no-owner \
       < "/path/to/restored-snapshot/postgres/$database.dump"
   end
   ```

   Replace `openparrot` when `OPENPARROT_POSTGRES_USER` uses another login. Treat any `pg_restore` error as a failed upgrade and do not start the remaining services.
5. Start the complete deployment, then verify service health, administrator login, protected Settings values, workspaces, and one complete message run.
