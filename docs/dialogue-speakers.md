# Speakers in generated dialogue

Newly generated dialogue audio (v1, v2 and v3) stores two optional integers on each transcript cue in the existing PostgreSQL JSONB arrays. The API returns the same fields on `transcriptCues` and, when available, `transcriptShortCues`. The `dialogueLines` array remains plain text.

- `speakerId` is 1 for Speaker1 and 2 for Speaker2 from the generation script. Either can open the conversation.
- `turnId` starts at 1 and increases only when the speaker changes. Every fragment in the same uninterrupted turn shares both IDs, across both tracks.

| Text | speakerId | turnId |
| --- | --- | --- |
| I need coffee before work. | 2 | 1 |
| I'm Maya, by the way. | 1 | 2 |
| I work at the book shop across the street. | 1 | 2 |
| Nice to meet you, Maya. | 2 | 3 |

Role-play combines consecutive main cues from the same speaker before assigning the first and second roles. Shadowing can still use individual subtitles. A client should use its previous grouping behavior if the IDs are missing or inconsistent.

The generator validates both speaker labels before synthesis. In verbatim mode, the backend maps the script to the words before splitting them into subtitles. If wording differs, the two transcribed voices must follow the same sequence of turns. Otherwise generation falls back to script timing. A subtitle edit can carry IDs forward when all the words still fit the prior speaker turns.

Existing lessons are untouched. No backfill, database migration or configuration change is required. For a release smoke test, generate a two-person lesson with a multi-sentence turn. Compare the generation response with a fresh lesson fetch, then play both roles and check that moving between sentences keeps the same voice until the reply.
