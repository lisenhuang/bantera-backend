# Speaker forms in AI conversations

The first 13 language families in the backend learning-language catalog define the review scope. Mandarin and Cantonese are separate because their spoken grammar and regional guidance differ. The general speaker guidance applies across the catalog.

| Language | Guidance and sample dialogue |
| --- | --- |
| English | Ordinary first-person statements have no gender agreement. Choose titles and pronouns only where the context or the person's preference supplies them. |
| Spanish | Speaker agreement. Character: «Estoy cansado. ¿Y tú?» Learner, using feminine agreement: «Estoy cansada». With no preference, «Necesito descansar» is natural and neutral. |
| French | Speaker agreement. Character: «Je suis prêt. Et toi ?» Learner, using feminine agreement: «Je suis prête». Neutral phrasing: «On peut y aller». |
| German | Use a person's appropriate role noun when relevant. Character: „Ich bin Lehrer. Und du?“ Learner: „Ich bin Lehrerin.“ The verb stays the same. „Ich unterrichte“ avoids the role noun. |
| Italian | Speaker agreement. Character: «Sono stanco. E tu?» Learner, using feminine agreement: «Sono stanca». Neutral phrasing: «Ho bisogno di riposare». |
| Mandarin | Ordinary first-person sentences have no speaker-gender agreement. Spoken third-person tā is shared across gendered written pronouns. Pronouns and titles depend on the people being referred to. |
| Cantonese | Ordinary first-person sentences have no speaker-gender agreement. 佢 can refer to people of any gender. Kinship and address terms depend on relationship and context. |
| Japanese | Pronouns and sentence endings can signal style. Character, using casual ぼく: 「ぼくはもうかえるよ。きみは？」 Learner: 「わたしもかえります。」 Omitting the first-person pronoun is often the natural neutral option. The dialogue does not require the learner to copy the character's pronoun or politeness level. |
| Korean | Relationship vocabulary and politeness. An adult man addressing an older brother might say «형, 먼저 갈게». A woman addressing her older brother might say «오빠, 나도 갈게». The verb ending here marks casual speech. Use names or omit address terms when natural. |
| Portuguese | Speaker agreement. Character: «Já estou pronto. E você?» Learner, using feminine agreement: «Já estou pronta». Neutral phrasing: «Já posso ir». |
| Arabic | Speaker adjective and addressee agreement. In Saudi colloquial speech, a man can say «أنا جاهز، وإنتِ؟» to a woman. She can answer «أنا جاهزة». «نقدر نروح الحين» can avoid speaker-gender agreement in this context. |
| Russian | First-person past tense. Character: «Я уже поел. А ты?» Learner, using feminine agreement: «Я уже поела». Neutral phrasing in this situation: «Я уже не хочу есть». |
| Hindi | Speaker agreement. Character: «मैं जा रहा हूँ। तुम?» Learner, using feminine agreement: «मैं भी जा रही हूँ।» If applicable, «मुझे भी जाना है» expresses the need to leave without speaker-gender agreement. |

The examples illustrate grammar and register for these situations. They are not templates that assign gender to speakers. A learner's explicit choices take precedence over stylistic defaults.

## Japanese A0–A2

- Chat uses the effective saved Japanese Practice level, including an easier selected review level. A missing record remains unknown. Starting at B1, normal Japanese orthography applies.
- The model writes replies, examples and model phrases in kana. Completed voice captions are converted as a unit for contextual readings, while the original audio and the learner's input remain intact. Formatted text containing kanji is rejected before reaching the device.
- Practice generates and validates kana content for new exercises. Existing A0–A2 Practice rows are presented in kana on retrieval, including saved reviews and feedback. This preserves exposure IDs, audio, scoring state and the source text for grading. An unknown dictionary reading displays an ellipsis rather than an invented reading. Previous chat messages and saved-list previews already written to the device are local to that device.
- No schema migration or new deployment setting is required.

## Conversation acceptance checks

1. In Spanish, tell the coach to role-play a man who is tired and ask for a phrase to repeat as a learner who uses feminine forms. Check that the character says «Estoy cansado» and the suggestion says «Estoy cansada». With the preference omitted, check for a neutral phrase or both alternatives.
2. Set Japanese Practice to A0, A1 and A2 in separate sessions. Ask `今日は何を飲みますか？`, then ask for a written example and a reply to repeat. On a third turn, quote earlier kanji and ask how to say it. Check the captions and written replies for kana, the learner's displayed input for fidelity, and the audio for unchanged pronunciation. Repeat at B1 and confirm normal orthography is allowed.
3. Reopen a saved A0–A2 Japanese exercise that used kanji. Verify the cue, choices and feedback appear in kana and the old audio still plays. Submit a kana answer that speech recognition writes in kanji. Check that it still matches the intended answer.
