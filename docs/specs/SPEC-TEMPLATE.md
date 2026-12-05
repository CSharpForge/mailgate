# Spec: <Feature name>

Status: Draft | Implemented | Deprecated
ID prefix: ABC
Owner area: <projects/folders that implement it>

## Purpose

One paragraph: what problem this feature solves and for whom.

## Requirements

Each requirement is one testable statement with a stable ID. The line must end with `— tests:` followed by
the test classes that verify it (comma separated), or `manual` when it cannot be automated (say how it is
checked in Verification). IDs are never reused; a removed requirement is struck through, not deleted.

- **ABC-001** The system MUST ... — tests: SomeTests, OtherTests

## Behaviour and edge cases

Anything a reader needs to understand the requirements: flows, states, error messages, limits.

## Security and privacy notes

Threats considered, data stored, what is deliberately not logged or shown.

## Configuration

Settings, defaults, and what happens when they are missing or invalid.

## Verification

How the requirements are checked: unit, integration, manual steps.

## Known limitations

Honest list of what this feature does not do.

## Change log

- YYYY-MM-DD: what changed and why (reference the requirement IDs touched).
