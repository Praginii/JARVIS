# Version 1.0.0 • Windows x64

Based on b982bbd. Changes implemented in this build

- Dashboard for status, emergency stop, private shutdown and recovery, voice readiness, profile history and learning controls.
- A database snapshot uses SQLite backup and quick_check. Restore validates the schema version, saves a rollback copy and cancels old pending approvals.
- PC Operator rejects contradictory completion, checks screen evidence, records partial outcomes, filters learned steps and avoids replaying duplicate edits, deletion, typing and terminal commands during a run.
- Desktop tool ownership is scoped to one run. PC Operator checks foreground context and frame age before sending input. A changing page within one window can still invalidate a target.
- Browser launch checks an exposed address field. The page body is unverified. Exact content read-back is used for text writes and edits.
- End-of-speech preference and additional Hindi stop commands. Existing defaults retained.
- CI runs selected offline tests. The local release test set excludes HTTP listener, cloud stub, phone, device and FFmpeg integration suites requiring a configured environment.

This is an unsigned personal build. Validate on a test profile before using it with real business data.
