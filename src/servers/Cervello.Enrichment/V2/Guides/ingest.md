# Guida cervello: ingest (registrazioni, trascrizioni, inbox)

Segui questi passi nell'ordine. Non saltarne nessuno.

## Una registrazione sola

1. Apri la trascrizione.
   - File già in OpenCloud: `cervello_transcript_open(path="cervello/inbox/<nome>.txt")`.
   - Allegato nella chat: `cervello_transcript_open(text=<testo>, title=<titolo esatto>)`. Il testo si manda una volta sola: da qui in poi usa `inbox_path` e `transcript_id` restituiti.
2. Leggi il risultato: `participants`, `unresolved`, `speakers` (blocchi, parole, quota per speaker), `blocks`. Per i blocchi lunghi usa `blockChars=0`, `fromBlock`, `toBlock`.
3. Risolvi le persone con `cervello_resolve(texts=[...], kind="person")`.
   - un candidato con confidenza `high`: usa il suo id (`e_...`).
   - più candidati vicini: chiedi all'operatore, mostra i candidati, non scegliere tu.
   - nessun candidato: chiedi se crearla con `cervello_remember` (vedi la guida `people`), oppure mettila in `participantsUnresolved`.
4. Decidi, leggendo i blocchi:
   - chi è ogni speaker (`speakers`);
   - i blocchi con l'etichetta sbagliata (`blockOverrides`);
   - i nomi scritti male (`replacements`, ricerca letterale);
   - un riassunto di un paragrafo (`summary`);
   - gli eventi davvero detti: decisioni, impegni, note (`events`). Se un evento riguarda un thread, un obiettivo, un progetto o una persona che non era presente, mettilo in `about` dell'evento (id da `cervello_resolve`, o una chiave `<tipo>:<nome>` come `thread:<nome>`).
5. Anteprima: `cervello_transcript_save(..., confirm=false)`. Mostrala all'operatore.
6. Solo dopo il suo ok: stessa chiamata con `confirm=true`.
7. Se il risultato è `partial`: dillo all'operatore e chiama `cervello_inbox_process(item=<item>, confirm=true)`. Se è `conflict`: dillo all'operatore e fermati, non ritentare.
8. Se `warnings` di `cervello_transcript_open` contiene `existing_attributed` (già salvata) o `id_conflict` (stesso id, testo diverso), dillo all'operatore prima di salvare.

## Tutta la inbox

- `cervello_inbox_process(confirm=false)` elenca cosa verrebbe fatto. Con l'ok, `confirm=true`.
- Ripeti finché `remaining` è maggiore di 0.
- Un grezzo senza versione pulita finisce archiviato con `needs_review`. Per attribuirlo bene: `cervello_transcript_open` sul suo `original.txt` archiviato, poi `cervello_transcript_save`.

## Un evento a mano

`cervello_timeline_log(kind, title, text, source, people, about, confirm=false)`, poi `confirm=true` dopo l'ok. `people` sono i presenti; `about` sono le entità di cui l'evento parla senza che abbiano partecipato (mai un altro evento). Per aggiungere un `about` a un evento già registrato, rimanda la stessa chiamata con lo stesso `at`.

## Regole

- Non inventare persone, fatti, date o eventi. Un nome sconosciuto resta sconosciuto.
- Non mandare mai il testo della trascrizione a `cervello_transcript_save`: mandi decisioni.
- Gli id vengono solo da `cervello_resolve` (o da ciò che un altro tool cervello ha restituito). Non comporli tu.
- Ogni evento ha una fonte. Per ciò che l'operatore dice in chat: `chat://claude/<data>` o `chat://chatgpt/<data>`.
- Le scritture si fanno sempre in due tempi: prima `confirm=false`, poi `confirm=true`.
