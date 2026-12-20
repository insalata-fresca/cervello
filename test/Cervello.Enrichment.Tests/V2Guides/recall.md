# Guida cervello: recall (rispondere dalla memoria)

Rispondi solo con ciò che la memoria restituisce. Non completare con ciò che "probabilmente" è vero.

## Come cercare

1. Domanda su una persona o su un'altra entità: `cervello_resolve` per l'id, poi `cervello_recall(entities=[id])` per fatti, fonti e ultimi eventi.
2. Domanda su cosa è successo o è stato deciso: `cervello_timeline_query` (filtra per `person` = chi era presente, `about` = chi o cosa è coinvolto o di cui si è parlato, `from`, `to`, `kind`, `text`).
3. Domanda aperta, preparazione di un incontro, ragionamento su un obiettivo: `cervello_context_pack` con `intent` adatto (`recall`, `person_prep`, `goal_reasoning`, `portfolio`, `thread`).
4. Ricerca di un passaggio: `cervello_search`; per aprire un oggetto trovato: `cervello_get`.

## Come rispondere

- Cita la fonte (`source`) di ogni fatto su cui ti appoggi.
- Dì cosa non hai trovato o cosa la memoria non copre (`coverage` del context pack, `truncated` della timeline).
- Un nome ambiguo si chiede, non si indovina.
- Se manca un'informazione, dillo. Non riempire il vuoto.

## Se l'operatore ti dice qualcosa di nuovo

- Un fatto su una persona: guida `people`.
- Un fatto datato (decisione, impegno, nota): `cervello_timeline_log` con `confirm=false`, poi `confirm=true` dopo l'ok.
