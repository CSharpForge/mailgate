#!/usr/bin/env bash
# Deploy to the Docker server: push, wait for the CI image (.github/workflows/image.yml), run it as
# compose project /opt/mailgate, verify. Settings: deploy/app.conf.
# Script: https://github.com/CSharpForge/app-deploy (--rollback, --status, SKIP_PUSH=1, ALLOW_DIRTY=1)
exec "${APP_DEPLOY:-$HOME/Desktop/Projects/app-deploy/deploy-app.sh}" "$@"
