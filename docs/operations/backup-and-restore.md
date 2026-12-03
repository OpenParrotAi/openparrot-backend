# Backup And Restore

The canonical deployment backup and restore guide is [deployments/common/operations/backup-and-restore.md](../../deployments/common/operations/backup-and-restore.md). The scripts and examples live beside that guide so the deployment bundle remains usable without this source repository.

## Account deletion

For irreversible account deletion, start deadlines, cleanup failures and deletion replay after restoring an older backup, follow the [account deletion runbook](account-deletion.md). Preserve recent deletion evidence before a restore and complete cleanup before opening access.
