# Guida cervello: persone

## Trovare

1. `cervello_resolve(texts=[...], kind="person")`. Passa tutti i nomi insieme; con `contextEntities` aiuti il ranking.
2. Per ogni nome guarda i candidati:
   - uno solo con confidenza `high`: usa il suo id (`e_...`).
   - più candidati vicini: mostrali (nome, confidenza, motivi) e chiedi all'operatore. Non scegliere.
   - nessuno: la persona non c'è. Chiedi se crearla.
3. Gli id vengono solo da questo tool. Non comporli.
4. Per la scheda: `cervello_recall(entities=[id])` (fatti, fonti, ultimi eventi, anche quelli che la riguardano senza che fosse presente).

## Creare o aggiornare

- `cervello_remember`. Prima `confirm=false`, mostra l'anteprima, poi `confirm=true` dopo l'ok.
- Creare: un `assert` con soggetto `{"new": {"kind": "person", "name": ...}}`, con le parole dell'operatore come evidenza. Prima controlla con `cervello_resolve` che non esista già.
- Aggiornare: un `assert` o un `relate` sull'id (`job_title`, `member_of`, `reports_to`, `alias`, ...); una correzione è `correct`, una cosa non più vera è `retract`.
- Una cosa da ricordare su una persona esistente: `assert` di una `note` con l'evidenza.
- `reports_to` punta all'id di una persona che esiste.
- Un evento che riguarda una persona (o un thread, un obiettivo) che non era presente: `about` dell'evento, non `participants`.

## Regole

- Scrivi solo ciò che l'operatore ha detto. Niente deduzioni.
- Ogni scrittura ha un'evidenza: per ciò che si dice in chat le parole dell'operatore (`operator_statement`) con la data.
- Gli alias si aggiungono solo se l'operatore ha confermato la grafia.
