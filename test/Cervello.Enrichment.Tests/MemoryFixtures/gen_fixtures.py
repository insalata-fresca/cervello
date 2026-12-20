#!/usr/bin/env python3
"""Generates the synthetic fixtures of docs/design/cervello-memoria-contract.md from one compact description.
Run:  python3 -I gen_fixtures.py   (from this directory; stdlib only; rewrites every generated file here).
All names, jobs and sentences are INVENTED. Ids are fixed so every expected response is byte-comparable.
Placeholders in expected responses: "<id:x>" matches any freshly minted id with prefix x_ (see scenarios.md)."""
import json, hashlib, os, re, unicodedata, copy

HERE = os.path.dirname(os.path.abspath(__file__))
def hx(n): return '%032x' % n
def jd(o): return json.dumps(o, sort_keys=True, separators=(',', ':'), ensure_ascii=False)
def write(name, obj):
    path = os.path.join(HERE, name); os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8') as f: f.write(json.dumps(obj, indent=2, ensure_ascii=False) + '\n')
def norm(t):
    t = unicodedata.normalize('NFKD', t); t = ''.join(c for c in t if not unicodedata.combining(c)).lower()
    return re.sub(r'\s+', ' ', re.sub(r'[^0-9a-z]+', ' ', t)).strip()
def sha(s): return hashlib.sha256(s.encode()).hexdigest()

# ------------------------------------------------------------------ the invented organisation
CH = {'alpha': dict(label='Alpha Desk', lm='2026-10-12T07:26:13Z', root=('alpha', 'Alpha Desk'),
                    units=[('u-a1', 'Analytics'), ('u-a2', 'Operations')]),
      'beta': dict(label='Beta Desk', lm='2026-10-12T08:01:00Z', root=('beta', 'Beta Desk'),
                   units=[('u-b1', 'Quant'), ('u-b2', 'Risk')])}
# (chart, unit id, name, job, site, contract, external, head)
ROWS1 = [
 ('alpha', 'alpha', 'Marta Quill', 'Head of Alpha Desk', 'VIE', 'permanent', False, True),
 ('alpha', 'u-a1', 'Iris Valdez', 'Analytics Lead', 'VIE', 'permanent', False, True),
 ('alpha', 'u-a1', 'Tomas Berg', 'Analyst', 'VIE', 'permanent', False, False),
 ('alpha', 'u-a1', 'Noor Fenwick', 'Analyst', 'PAR', 'fixed_term', False, False),
 ('alpha', 'u-a2', 'Dario Lenz', 'Operations Lead', 'VIE', 'permanent', False, True),
 ('alpha', 'u-a2', 'Jo Marek', 'Operator', 'VIE', 'service_provider', True, False),
 ('alpha', 'u-a2', 'Tomas Lindqvist', 'Operator', 'VIE', 'permanent', False, False),
 ('beta', 'beta', 'Wanda Oyelaran', 'Head of Beta Desk', 'SIN', 'permanent', False, True),
 ('beta', 'u-b1', 'Iris Valdez', 'Quant Analyst', 'SIN', 'permanent', False, False),
 ('beta', 'u-b1', 'Pavel Rho', 'Quant Lead', 'SIN', 'permanent', False, True),
 ('beta', 'u-b1', 'Ines Calloway', 'Quant', 'SIN', 'fixed_term', False, False),
 ('beta', 'u-b2', 'Jo Marek', 'Risk Controller', 'SIN', 'permanent', False, False),
 ('beta', 'u-b2', 'Henrik Sato', 'Risk Lead', 'SIN', 'permanent', False, True),
 ('beta', 'u-b2', 'Lea Abate', 'Risk Analyst', 'SIN', 'permanent', False, False)]
LM2 = {'alpha': '2026-11-20T07:00:00Z', 'beta': '2026-11-20T07:05:00Z'}
ROWS2 = [r for r in ROWS1 if r[2] not in ('Tomas Lindqvist', 'Lea Abate')]
ROWS2 = [(c, u, n, ('Senior Analyst' if n == 'Noor Fenwick' else j), s, k, e, h) for (c, u, n, j, s, k, e, h) in ROWS2]
ROWS2.insert(4, ('alpha', 'u-a1', 'Rosa Delgado', 'Analyst', 'VIE', 'permanent', False, False))
OPERATOR = dict(chart='alpha', name='Tomas Berg', unit_title='Analytics')
EID = {}   # logical name -> entity id
for i, k in enumerate(['marta', 'irisA', 'tomasB', 'noor', 'dario', 'joA', 'tomasL']): EID[k] = 'e_' + hx(0xa001 + i)
for i, k in enumerate(['wanda', 'irisB', 'pavel', 'ines', 'joB', 'henrik', 'lea']): EID[k] = 'e_' + hx(0xb001 + i)
for i, k in enumerate(['u:alpha', 'u:u-a1', 'u:u-a2', 'u:beta', 'u:u-b1', 'u:u-b2']): EID[k] = 'e_' + hx(0xc001 + i)
for i in range(1, 7): EID['ev%d' % i] = 'e_' + hx(0xd000 + i)
EID['fred'] = 'm_' + hx(0xf001)
PERSON = {('alpha', 'marta quill'): 'marta', ('alpha', 'iris valdez'): 'irisA', ('alpha', 'tomas berg'): 'tomasB',
          ('alpha', 'noor fenwick'): 'noor', ('alpha', 'dario lenz'): 'dario', ('alpha', 'jo marek'): 'joA',
          ('alpha', 'tomas lindqvist'): 'tomasL', ('beta', 'wanda oyelaran'): 'wanda', ('beta', 'iris valdez'): 'irisB',
          ('beta', 'pavel rho'): 'pavel', ('beta', 'ines calloway'): 'ines', ('beta', 'jo marek'): 'joB',
          ('beta', 'henrik sato'): 'henrik', ('beta', 'lea abate'): 'lea'}
DISPLAY = {v: k[1].title() for k, v in PERSON.items()}
DISPLAY['irisA'] = DISPLAY['irisB'] = 'Iris Valdez'
UNIT_TITLE = {'alpha': 'Alpha Desk', 'u-a1': 'Analytics', 'u-a2': 'Operations', 'beta': 'Beta Desk', 'u-b1': 'Quant', 'u-b2': 'Risk'}
UNIT_CHART = {'alpha': 'alpha', 'u-a1': 'alpha', 'u-a2': 'alpha', 'beta': 'beta', 'u-b1': 'beta', 'u-b2': 'beta'}
PARENT = {'u-a1': 'alpha', 'u-a2': 'alpha', 'u-b1': 'beta', 'u-b2': 'beta'}

# ------------------------------------------------------------------ the seed ledger (export format)
T = {k: [] for k in ['change_set', 'entity', 'entity_key', 'mention', 'document', 'document_revision', 'import', 'source_record',
                     'event_version', 'statement', 'review', 'retraction', 'evidence', 'evidence_state']}
PREDS = [('name', None, ['text'], None, 'multi'), ('alias', None, ['text'], None, 'multi'), ('same_as', None, ['entity'], None, 'multi'), ('refers_to', None, ['entity'], None, 'multi'),
         ('part_of', ['org_unit'], ['entity', 'unknown', 'none'], ['org_unit'], 'single'), ('member_of', ['person'], ['entity', 'unknown', 'none'], ['org_unit'], 'multi'),
         ('reports_to', ['person'], ['entity', 'unknown', 'none'], ['person'], 'single'), ('head_of', ['person'], ['entity', 'unknown', 'none'], ['org_unit'], 'multi'),
         ('job_title', ['person'], ['text', 'unknown', 'none'], None, 'single'), ('site', ['person'], ['text', 'unknown', 'none'], None, 'single'),
         ('contract_kind', ['person'], ['text', 'unknown', 'none'], None, 'single'), ('is_external', ['person'], ['literal', 'unknown'], None, 'single'),
         ('self', ['person'], ['none'], None, 'multi'), ('participated_in', ['person'], ['entity'], ['event'], 'multi'), ('note', None, ['text'], None, 'multi')]
C = dict(s=0x1000, n=0x3000, r=0x4000, i=0x5000, w=0x6000)
def nid(p): C[p] += 1; return '%s_%s' % (p, hx(C[p]))
SID = {}     # (logical subject, predicate, scope) -> statement id
SREC = {}    # record_key -> (source record id)
STM_BY_ROW = {}  # (chart, record_key) -> [statement ids]

def change_set(rev, at, tool, interface, kind, key, result, undo_of=None):
    T['change_set'].append(dict(revision=rev, id='c_' + hx(0x900 + rev), recorded_at=at, actor='operator' if interface != 'import' else 'import:' + tool,
        interface=interface, tool=tool, kind=kind, source=dict(type='import' if interface == 'import' else 'chat', ref=('import:' + tool) if interface == 'import' else 'chat://claude/2026-12-02'), idempotency_key=key, request_sha256=sha(key), expected_revision=None, undo_of=undo_of,
        summary={}, result=result))
def add_stmt(cs, seq, subj, pred, vk, val, scope, basis, cert, d, ev, review='accepted', mention=False):
    sid = nid('s')
    row = dict(id=sid, change_set=cs, seq=seq, subject_entity=None if mention else subj, subject_mention=subj if mention else None, predicate=pred, polarity='affirmed',
               value_kind=vk, value_entity=val if vk == 'entity' else None, value_literal=val if vk == 'literal' else None,
               value_text=val if vk == 'text' else None, qualifiers=({'scope': scope} if scope else {}), basis=basis, certainty=cert,
               corrects=None, vf_prec='unknown', vf_lo=None, vf_hi=None, vt_prec='last_seen', vt_lo=d, vt_hi=d, wording=None, said_at=None, anchor=d)
    T['statement'].append(row)
    for e in ev: T['evidence'].append(dict(id=nid('n'), statement=sid, review=None, retraction=None, change_set=cs, **e))
    T['review'].append(dict(id=nid('w'), statement=sid, state=review, change_set=cs, reason=None))
    return sid
def evrow(kind, **kw):
    base = dict(kind=kind, source_record=None, document_revision=None, locator=None, interface=None, wording=None, said_at=None,
                premises=None, rationale=None, ref=None, limitation=None)
    base.update(kw); return base

def chart_doc(rows, lms, only=None):
    charts = []
    for cid, c in CH.items():
        if only and cid != only: continue
        rid, rt = c['root']
        def mem(u): return [dict(name=n, job=j, site=s, contract=k, external=e, head=h) for (cc, uu, n, j, s, k, e, h) in rows if cc == cid and uu == u]
        units = [dict(id=u, title=t, path=rt + ' / ' + t, depth=1, members=mem(u), units=[]) for (u, t) in c['units']]
        charts.append(dict(id=cid, label=c['label'], source=dict(file='data.%s.json.txt' % cid, last_modified=lms[cid],
                           sha256=sha(cid + lms[cid])), root=dict(id=rid, title=rt, path=rt, depth=0, members=mem(rid), units=units)))
    return dict(org_chart=dict(schema=1, people='named', about='INVENTED fixture', site_codes={'VIE': 'Vienna', 'PAR': 'Paris', 'SIN': 'Singapore'}), charts=charts)
LM1 = {k: v['lm'] for k, v in CH.items()}
DOC1, DOC2 = chart_doc(ROWS1, LM1), chart_doc(ROWS2, LM2)

def rec_key(c, u, n, k=0): return '%s|%s|%s|%d' % (c, u, norm(n), k)
def import_chart(cid, rows, lm, rev, at, doc_sha, prev_import=None):
    D = lm[cid][:10]; imp = nid('i'); recs = {}
    change_set(rev, at, 'import.org-chart', 'import', 'import', 'org-2026-10-12:%s' % cid, dict(status='committed', revision=rev, seed=True))
    T['import'].append(dict(id=imp, change_set=rev, kind='org_chart', scope='chart:' + cid, file_sha256=doc_sha, observed_on=D,
                            complete=(cid == 'alpha'), previous_import=prev_import, meta=dict(source_file='org/org_chart.yaml')))
    def srec(key, path, orig):
        rid = nid('r'); recs[key] = rid
        T['source_record'].append(dict(id=rid, import_=imp, record_key=key, path=path, original=orig, original_sha256=sha(jd(orig)))); return rid
    seq = 0
    for u, t in [CH[cid]['root']] + CH[cid]['units']:
        e = EID['u:' + u]; T['entity'].append(dict(id=e, kind='org_unit', created_provisional=False, change_set=rev))
        T['entity_key'].append(dict(namespace='chart_unit', key='%s|%s' % (cid, u), entity=e, change_set=rev))
        r = srec('%s|unit|%s' % (cid, u), 'units/' + u, dict(id=u, title=t))
        SID[('u:' + u, 'name')] = add_stmt(rev, seq, e, 'name', 'text', t, 'chart:' + cid, 'declared', 'firm', D, [evrow('source_record', source_record=r)]); seq += 1
        if u in PARENT:
            SID[('u:' + u, 'part_of')] = add_stmt(rev, seq, e, 'part_of', 'entity', EID['u:' + PARENT[u]], 'chart:' + cid, 'declared', 'firm', D, [evrow('source_record', source_record=r)]); seq += 1
    seen = {}; heads = {}
    for (c, u, n, j, s, k, ext, h) in rows:
        if c != cid: continue
        who = PERSON[(cid, norm(n))]; e = EID[who]
        kk = sum(1 for key in recs if key.startswith('%s|%s|%s|' % (cid, u, norm(n)))); key = rec_key(cid, u, n, kk)
        r = srec(key, 'members/' + key, dict(name=n, job=j, site=s, contract=k, external=ext, head=h))
        ev = [evrow('source_record', source_record=r)]; sc = 'chart:%s/unit:%s' % (cid, u)
        if who not in seen:
            seen[who] = 1; T['entity'].append(dict(id=e, kind='person', created_provisional=True, change_set=rev))
            T['entity_key'].append(dict(namespace='chart_row', key=key, entity=e, change_set=rev))
            SID[(who, 'name')] = add_stmt(rev, seq, e, 'name', 'text', n, 'chart:' + cid, 'declared', 'firm', D, ev); seq += 1
        for pred, vk, val in [('member_of', 'entity', EID['u:' + u]), ('job_title', 'text', j), ('site', 'text', s), ('contract_kind', 'text', k), ('is_external', 'literal', ext)]:
            SID[(who, pred, u)] = add_stmt(rev, seq, e, pred, vk, val, sc, 'declared', 'firm', D, ev); seq += 1
        if h:
            SID[(who, 'head_of', u)] = add_stmt(rev, seq, e, 'head_of', 'entity', EID['u:' + u], sc, 'declared', 'firm', D, ev); seq += 1; heads.setdefault(u, []).append(who)
    byunit = {}
    for (c, u, n, *_r) in rows:
        if c == cid: byunit.setdefault(u, []).append(PERSON[(cid, norm(n))])
    def derive(m, h, rule, prem):
        SID[(m, 'reports_to', h)] = add_stmt(rev, nxt(), EID[m], 'reports_to', 'entity', EID[h], 'chart:' + cid, 'inferred', 'likely', D,
            [evrow('agent_inference', premises=prem, rationale='org-chart rule ' + rule)])
    cnt = [seq]
    def nxt(): cnt[0] += 1; return cnt[0] - 1
    for u, hs in heads.items():
        if len(hs) == 1:
            for m in byunit[u]:
                if m != hs[0]: derive(m, hs[0], 'R1', [SID[(m, 'member_of', u)], SID[(hs[0], 'head_of', u)]])
    for u, hs in heads.items():
        if len(hs) == 1 and u in PARENT and len(heads.get(PARENT[u], [])) == 1:
            derive(hs[0], heads[PARENT[u]][0], 'R2', [SID[(hs[0], 'head_of', u)], SID[(heads[PARENT[u]][0], 'head_of', PARENT[u])]])
    return imp, recs, cnt[0]

imp_a, recs_a, nA = import_chart('alpha', ROWS1, LM1, 1, '2026-12-02T09:00:00.000000Z', sha(jd(DOC1)))
# operator self (decision T3), in the same change-set as chart alpha
T['evidence'].append(dict(id=nid('n'), statement=add_stmt(1, nA, EID['tomasB'], 'self', 'none', None, '', 'declared', 'firm', LM1['alpha'][:10], [], review='accepted'),
    review=None, retraction=None, change_set=1, **evrow('operator_statement', interface='other', wording='decision T3: the operator is this entity', said_at='2026-12-02')))
imp_b, recs_b, nB = import_chart('beta', ROWS1, LM1, 2, '2026-12-02T09:01:00.000000Z', sha(jd(DOC1)))
LINKS = []
for who_a, who_b in [('irisA', 'irisB'), ('joA', 'joB')]:
    LINKS.append(add_stmt(2, nB + len(LINKS), EID[who_a], 'same_as', 'entity', EID[who_b], '', 'inferred', 'tentative', LM1['beta'][:10],
        [evrow('agent_inference', premises=[SID[(who_a, 'name')], SID[(who_b, 'name')]], rationale='equal normalised full name')], review='proposed'))
SID[('link', 'iris')], SID[('link', 'jo')] = LINKS
# fix import_ key name for export
for r in T['source_record']: r['import'] = r.pop('import_')

# events (revision 3): six events with participants
EV = [('ev1', '2026-09-15T10:00', 'meeting', 'Ops review', ['dario', 'tomasL', 'tomasB']),
      ('ev2', '2026-10-06T14:00', 'meeting', 'Ops sync', ['dario', 'tomasL', 'joA']),
      ('ev3', '2026-10-27T09:30', 'meeting', 'Analytics weekly', ['tomasB', 'irisA', 'noor']),
      ('ev4', '2026-11-10T16:00', 'meeting', 'Quant sync', ['tomasB', 'irisB', 'pavel']),
      ('ev5', '2026-11-24T11:00', 'meeting', 'Ops planning', ['dario', 'tomasL', 'fred']),
      ('ev6', '2026-12-01T10:00', 'meeting', 'Ops review two', ['dario', 'tomasL', 'tomasB'])]
change_set(3, '2026-12-02T09:05:00.000000Z', 'cervello_timeline_log', 'other', 'write', 'seed-events', dict(status='committed', revision=3, seed=True))
T['mention'].append(dict(id=EID['fred'], surface='Fred', kind_hint='person', context={'event': EID['ev5']}, change_set=3))
seq = 0
for k, at, kind, title, ppl in EV:
    T['entity'].append(dict(id=EID[k], kind='event', created_provisional=False, change_set=3))
    T['entity_key'].append(dict(namespace='legacy_event', key='ev_' + k, entity=EID[k], change_set=3))
    T['event_version'].append(dict(id='e_' + hx(0xe000 + int(k[2:])), event=EID[k], change_set=3, void=False, kind=kind, occurred_local=at + ':00',
                                   occurred_prec='minute', title=title, summary=None, document_revision=None, locator={'sources': ['chat://claude/2026-12-02']}))
    day = at[:10]
    for p in ppl:
        row = add_stmt(3, seq, EID[p], 'participated_in', 'entity', EID[k], '', 'observed', 'firm', day,
            [evrow('operator_statement', interface='other', wording='participants of ' + title, said_at='2026-12-02')], mention=(p == 'fred')); seq += 1
        T['statement'][-1].update(vf_prec='day', vf_lo=day, vf_hi=day, vt_prec='day', vt_lo=day, vt_hi=day)
        SID[(p, 'participated_in', k)] = row

def export_lines(upto=None):
    prefix = dict(entity='e_', statement='s_')
    order = ['change_set', 'entity', 'entity_key', 'mention', 'document', 'document_revision', 'import', 'source_record', 'event_version',
             'statement', 'review', 'retraction', 'evidence', 'evidence_state']
    counts = {t: len(T[t]) for t in order}
    lines = [jd(dict(t='header', format='cervello-mem-export/2', semantic_version=1, norm_rule='mem.norm/1', head=3, counts=counts,
                     norm_vectors=[['Iris Valdéz', 'iris valdez'], ["O'Neil-Smith", 'o neil smith'], ['  Jo   MAREK ', 'jo marek']]))]
    for n, sj, vk, ve, card in PREDS: lines.append(jd(dict(t='predicate_def', name=n, subject_kinds=sj, value_kinds=vk, value_ekinds=ve, cardinality=card)))
    for t in order:
        for r in T[t]: lines.append(jd(dict(r, t=t)))
    body = ''.join(l + '\n' for l in lines)
    lines.append(jd(dict(t='footer', rows=len(lines) - 1, sha256=hashlib.sha256(body.encode()).hexdigest())))
    return ''.join(l + '\n' for l in lines)
with open(os.path.join(HERE, 'seed.history.jsonl'), 'w', encoding='utf-8') as f: f.write(export_lines())

# ------------------------------------------------------------------ helpers for expected answers
def stmt(who, pred, u=None): return SID[(who, pred, u)] if u else SID[(who, pred)]
OBS = LM1['alpha'][:10]
def cls(day, D):   # snapshot statement: vf unknown, vt last_seen D (all imported statements of the seed observed on D)
    if day == D: return 'supported', 'observed'
    return ('possible', 'carried') if day > D else ('unknown', 'dates_unknown')
def ev_sum(kind='source_record', on=None): return {'id': '<id:n>', 'kind': kind, 'observed_on': on}  # observed_on is derived from source_record -> import
def sview(sid, who, pred, val, scope, basis, cert, D, today_day, evidence):
    c, r = cls(today_day, D)
    return dict(id=sid, subject=EID[who], polarity='affirmed', value=val, qualifiers={'scope': scope}, basis=basis, certainty=cert, review='accepted', authoritative=True,
        time=dict(**{'from': {'precision': 'unknown'}, 'to': {'precision': 'last_seen', 'date': D}}, wording=None, said_at=None, anchor=D, **{'class': c}, reason=r),
        evidence=evidence, corrects=None, retracted=None)
def person_statements(who, chart, unit, row, today_day):
    D = LM1[chart][:10]; n, j, s, k, ext, h = row[2:]; sc = 'chart:%s/unit:%s' % (chart, unit); ev = [dict(ev_sum(on=D), id='<id:n>')]
    out = {'name': [sview(stmt(who, 'name'), who, 'name', {'text': n}, 'chart:' + chart, 'declared', 'firm', D, today_day, ev)],
           'member_of': [sview(stmt(who, 'member_of', unit), who, 'member_of', {'entity': EID['u:' + unit]}, sc, 'declared', 'firm', D, today_day, ev)],
           'job_title': [sview(stmt(who, 'job_title', unit), who, 'job_title', {'text': j}, sc, 'declared', 'firm', D, today_day, ev)],
           'site': [sview(stmt(who, 'site', unit), who, 'site', {'text': s}, sc, 'declared', 'firm', D, today_day, ev)],
           'contract_kind': [sview(stmt(who, 'contract_kind', unit), who, 'contract_kind', {'text': k}, sc, 'declared', 'firm', D, today_day, ev)],
           'is_external': [sview(stmt(who, 'is_external', unit), who, 'is_external', {'literal': ext}, sc, 'declared', 'firm', D, today_day, ev)]}
    if h: out['head_of'] = [sview(stmt(who, 'head_of', unit), who, 'head_of', {'entity': EID['u:' + unit]}, sc, 'declared', 'firm', D, today_day, ev)]
    return out
def resolved_of(statements):
    return {p: [dict(statement=s['id'], value=s['value'], scope=s['qualifiers']['scope'], **{'class': s['time']['class']}) for s in v]
            for p, v in statements.items() if p != 'name'}
def row_of(who, chart): return next(r for r in ROWS1 if r[0] == chart and PERSON[(chart, norm(r[2]))] == who)

# ------------------------------------------------------------------ requests and responses
def pair(name, req, resp): write(name + '.request.json', req); write(name + '.response.json', resp)
BY = dict(logged_by='claude', tool='cervello_remember')

# ---- resolve
def reason_co(events, with_): return dict(signal='co_participation', detail=dict(events=len(events), window_days=90, **{'with': with_}), basis='observed',
        evidence=[dict(type='event', id=EID[e], occurred_at=dict((k, a) for k, a, *_ in EV)[e]) for e in events])
tL = dict(rank=1, entity=EID['tomasL'], label='high', display_name='Tomas Lindqvist', kind='person', identity=dict(status='single', links=[]),
    members=[dict(entity=EID['tomasL'], scope='chart:alpha', summary=dict(units=['Operations'], job_title='Operator', site='VIE'))],
    signals=dict(attribution=0, co_participation=3, org_distance=0, name_quality=70),
    reasons=[reason_co(['ev1', 'ev2', 'ev5'], [EID['dario'], EID['tomasB']]),
             dict(signal='org_proximity', detail=dict(distance=0, via='reports_to'), basis='inferred', evidence=[dict(type='statement', id=stmt('tomasL', 'reports_to', 'dario'))]),
             dict(signal='name_match', detail=dict(quality=70, rule='first_name'), basis='declared', evidence=[dict(type='statement', id=stmt('tomasL', 'name'))])])
tB = dict(rank=2, entity=EID['tomasB'], label='medium', display_name='Tomas Berg', kind='person', identity=dict(status='single', links=[]),
    members=[dict(entity=EID['tomasB'], scope='chart:alpha', summary=dict(units=['Analytics'], job_title='Analyst', site='VIE'))],
    signals=dict(attribution=0, co_participation=1, org_distance=3, name_quality=70),
    reasons=[reason_co(['ev1'], [EID['dario']]),
             dict(signal='org_proximity', detail=dict(distance=3, via='unit_tree'), basis='declared', evidence=[dict(type='statement', id=stmt('tomasB', 'member_of', 'u-a1')), dict(type='statement', id=stmt('dario', 'member_of', 'u-a2'))]),
             dict(signal='name_match', detail=dict(quality=70, rule='first_name'), basis='declared', evidence=[dict(type='statement', id=stmt('tomasB', 'name'))])])
pair('resolve.first-name-with-context',
     dict(texts=['Tomas'], kind='person', context_entities=[EID['dario']], meeting_date='2026-12-01', meeting_event=EID['ev6'], limit=5),
     dict(revision=3, results=[dict(text='Tomas', kind='person', suggested_action='use', new_entity_hint=False, candidates=[tL, tB])]))
irisG = dict(rank=1, entity=EID['irisA'], label='medium', display_name='Iris Valdez', kind='person',
    identity=dict(status='candidate_group', links=[SID[('link', 'iris')]]),
    members=[dict(entity=EID['irisA'], scope='chart:alpha', summary=dict(units=['Analytics'], job_title='Analytics Lead', site='VIE')),
             dict(entity=EID['irisB'], scope='chart:beta', summary=dict(units=['Quant'], job_title='Quant Analyst', site='SIN'))],
    signals=dict(attribution=0, co_participation=1, org_distance=0, name_quality=100),
    reasons=[dict(signal='name_match', detail=dict(quality=100, rule='full_name'), basis='declared', evidence=[dict(type='statement', id=stmt('irisA', 'name')), dict(type='statement', id=stmt('irisB', 'name'))]),
             dict(signal='candidate_link', detail=dict(review='proposed', rule='equal normalised full name'), basis='inferred', evidence=[dict(type='statement', id=SID[('link', 'iris')])]),
             reason_co(['ev3'], [EID['tomasB']]),
             dict(signal='org_proximity', detail=dict(distance=0, via='reports_to'), basis='inferred', evidence=[dict(type='statement', id=stmt('tomasB', 'reports_to', 'irisA'))])])
irisG['reasons'][2]['detail']['events'] = 1
pair('resolve.accented-full-name',
     dict(texts=['iris valdéz'], kind='person', meeting_date='2026-12-01', limit=5),
     dict(revision=3, results=[dict(text='iris valdéz', kind='person', suggested_action='ask_operator', new_entity_hint=False, candidates=[irisG])]))
pair('resolve.unknown-name', dict(texts=['Zyx Quorra'], kind='person', limit=5),
     dict(revision=3, results=[dict(text='Zyx Quorra', kind='person', suggested_action='ask_operator', new_entity_hint=True, candidates=[])]))

# ---- recall
stA = person_statements('irisA', 'alpha', 'u-a1', row_of('irisA', 'alpha'), '2026-10-12')
stA['reports_to'] = [sview(stmt('irisA', 'reports_to', 'marta'), 'irisA', 'reports_to', {'entity': EID['marta']}, 'chart:alpha', 'inferred', 'likely', '2026-10-12', '2026-10-12', [dict(id='<id:n>', kind='agent_inference', observed_on=None)])]
recA = dict(revision=3, as_of='2026-10-12', entities=[dict(entity=EID['irisA'], canonical=EID['irisA'], kind='person', display_name='Iris Valdez', self=False,
    identity=dict(merged_from=[], candidate_links=[dict(statement=SID[('link', 'iris')], **{'with': EID['irisB']}, review='proposed')]),
    resolved=resolved_of(stA), statements=dict(stA, same_as=[dict(id=SID[('link', 'iris')], subject=EID['irisA'], polarity='affirmed', value={'entity': EID['irisB']}, qualifiers={}, basis='inferred', certainty='tentative', review='proposed', authoritative=False,
        time=dict(**{'from': {'precision': 'unknown'}, 'to': {'precision': 'last_seen', 'date': '2026-10-12'}}, wording=None, said_at=None, anchor='2026-10-12', **{'class': 'supported'}, reason='observed'),
        evidence=[dict(id='<id:n>', kind='agent_inference', observed_on=None)], corrects=None, retracted=None)]),
    conflicts=[], events=dict(recent=[], total=0), truncated=False)], related=[])
pair('recall.person-as-of-snapshot-date', dict(entities=[EID['irisA']], as_of='2026-10-12', depth=0), recA)
# depth 1 for Dario, today (2026-12-02): statements are carried possibles
stD = person_statements('dario', 'alpha', 'u-a2', row_of('dario', 'alpha'), '2026-12-02')
def rel(eid, kind, name, via_pred, via_stmt, direction, resolved=None):
    return dict(entity=eid, kind=kind, display_name=name, via=dict(predicate=via_pred, statement=via_stmt, direction=direction), depth=1, resolved=resolved or {})
def unit_res(u): return {'name': [dict(statement=SID[('u:' + u, 'name')], value={'text': UNIT_TITLE[u]}, scope='chart:' + UNIT_CHART[u], **{'class': 'possible'})]}
def pres(who, ch, u): return resolved_of(person_statements(who, ch, u, row_of(who, ch), '2026-12-02'))
related = [rel(EID['u:u-a2'], 'org_unit', 'Operations', 'member_of', stmt('dario', 'member_of', 'u-a2'), 'out', unit_res('u-a2')),
           rel(EID['marta'], 'person', 'Marta Quill', 'reports_to', stmt('dario', 'reports_to', 'marta'), 'out', pres('marta', 'alpha', 'alpha')),
           rel(EID['joA'], 'person', 'Jo Marek', 'reports_to', stmt('joA', 'reports_to', 'dario'), 'in', pres('joA', 'alpha', 'u-a2')),
           rel(EID['tomasL'], 'person', 'Tomas Lindqvist', 'reports_to', stmt('tomasL', 'reports_to', 'dario'), 'in', pres('tomasL', 'alpha', 'u-a2'))]
for k in ['ev1', 'ev2', 'ev5', 'ev6']:
    ti = next(e for e in EV if e[0] == k)
    related.append(rel(EID[k], 'event', ti[3], 'participated_in', stmt('dario', 'participated_in', k), 'out'))
stD2 = dict(stD, reports_to=[dict(sview(stmt('dario', 'reports_to', 'marta'), 'dario', 'reports_to', {'entity': EID['marta']}, 'chart:alpha', 'inferred', 'likely', '2026-10-12', '2026-12-02', [dict(id='<id:n>', kind='agent_inference', observed_on=None)]))])
recD = dict(revision=3, as_of=None, entities=[dict(entity=EID['dario'], canonical=EID['dario'], kind='person', display_name='Dario Lenz', self=False,
    identity=dict(merged_from=[], candidate_links=[]), resolved=resolved_of(stD2), statements=stD2, conflicts=[],
    events=dict(recent=[dict(event=EID[k], occurred_at=next(e for e in EV if e[0] == k)[1], kind='meeting', title=next(e for e in EV if e[0] == k)[3]) for k in ['ev6', 'ev5', 'ev2', 'ev1']], total=4), truncated=False)],
    related=related)
recD['as_of'] = '2026-12-02'
pair('recall.person-depth-1', dict(entities=[EID['dario']], depth=1), recD)

# ---- explain
sj = stmt('irisA', 'job_title', 'u-a1'); r_iris = recs_a[rec_key('alpha', 'u-a1', 'Iris Valdez')]
pair('explain.statement', dict(statement=sj),
     dict(revision=3, statement=sview(sj, 'irisA', 'job_title', {'text': 'Analytics Lead'}, 'chart:alpha/unit:u-a1', 'declared', 'firm', OBS, '2026-12-02', []) | {'evidence': [dict(
              id='<id:n>', kind='source_record', observed_on=OBS, **{'import': imp_a, 'record_key': rec_key('alpha', 'u-a1', 'Iris Valdez'), 'path': 'members/' + rec_key('alpha', 'u-a1', 'Iris Valdez'),
              'original': dict(name='Iris Valdez', job='Analytics Lead', site='VIE', contract='permanent', external=False, head=True)})]},
          history=[dict(revision=1, recorded_at='2026-12-02T09:00:00.000000Z', action='asserted', detail=dict(id=sj)),
                   dict(revision=1, recorded_at='2026-12-02T09:00:00.000000Z', action='evidence_added', detail=dict(id='<id:n>', kind='source_record')),
                   dict(revision=1, recorded_at='2026-12-02T09:00:00.000000Z', action='review_accepted', detail=dict(id='<id:w>', reason=None))],
          corrected_by=[], corrects=None, review_history=[dict(revision=1, state='accepted')], retractions=[],
          change_set=dict(revision=1, interface='import', tool='import.org-chart', kind='import', undo_of=None)))
pair('explain.change-set', dict(change_set=3),
     dict(revision=3, change_set=dict(revision=3, recorded_at='2026-12-02T09:05:00.000000Z', actor='operator', interface='other', tool='cervello_timeline_log', kind='write', undo_of=None, undone_by=None,
          counts=dict(entity=6, entity_key=6, mention=1, event_version=6, statement=18, evidence=18, review=18, retraction=0), truncated=False,
          items=[dict(type='event_version', id='<id:e>')]), ))
pair('explain.candidate', dict(candidate=EID['irisB'], text='iris valdéz', meeting_date='2026-12-01'),
     dict(revision=3, candidate=EID['irisB'], text='iris valdéz', rank_among=1, identity=dict(status='candidate_group', links=[dict(statement=SID[('link', 'iris')], review='proposed',
          evidence=[dict(kind='agent_inference', premises=[stmt('irisA', 'name'), stmt('irisB', 'name')], rationale='equal normalised full name')])]),
          reasons=irisG['reasons']))

# ---- remember (each pair runs against the seed unless a sequence says otherwise)
OP = dict(evidence=[dict(kind='operator_statement', wording='Iris moved team recently', said_at='2026-12-02')])
vague_op = dict(op='assert', ref='$s1', subject=EID['irisB'], predicate='note', value=dict(text='moved to another team'), basis='declared', certainty='firm',
                valid=dict({'from': dict(precision='approx'), 'to': dict(precision='open'), 'wording': 'recently', 'said_at': '2026-12-02'}))
req_v = dict(idempotency_key='fx-vague-0001', confirm=True, evidence=OP['evidence'], operations=[vague_op], logged_at='2026-12-02T09:12', **BY)
pair('remember.assert-vague-time', req_v,
     dict(status='committed', revision=4, replayed=False, ids_final=True, results=[dict(index=0, op='assert', action='created', ref='$s1', statement='<id:s>', entities=[], mentions=[])], conflicts=[], warnings=[]))
pair('remember.preview', dict(req_v, confirm=False, idempotency_key='fx-vague-0002'),
     dict(status='preview', revision=3, replayed=False, ids_final=False, results=[dict(index=0, op='assert', action='created', ref='$s1', statement='<id:s>', entities=[], mentions=[])], conflicts=[], warnings=[]))
mq = dict(question='Are %s (Iris Valdez, chart alpha) and %s (Iris Valdez, chart beta) the same person?' % (EID['irisA'], EID['irisB']))
pair('remember.merge-needs-confirmation',
     dict(idempotency_key='fx-merge-0001', confirm=True, operations=[dict(op='merge', a=EID['irisA'], b=EID['irisB'], reason='same name', evidence=[dict(kind='agent_inference', premises=[stmt('irisA', 'name'), stmt('irisB', 'name')], rationale='equal normalised full name')])], logged_at='2026-12-02T09:12', **BY),
     dict(status='confirmation_required', revision=3, requests=[dict(op_index=0, code='identity_change', needs='operator_statement', entities=[EID['irisA'], EID['irisB']], **mq)]))
pair('remember.correct-needs-confirmation',
     dict(idempotency_key='fx-correct-0001', confirm=True, operations=[dict(op='correct', target=stmt('noor', 'job_title', 'u-a1'), range='whole',
          replacement=dict(subject=EID['noor'], predicate='job_title', value=dict(text='Senior Analyst'), basis='declared', certainty='likely'), evidence=[dict(kind='agent_inference', premises=[stmt('noor', 'job_title', 'u-a1')], rationale='a note mentions a promotion')])], logged_at='2026-12-02T09:12', **BY),
     dict(status='confirmation_required', revision=3, requests=[dict(op_index=0, code='confirmed_statement', needs='operator_statement_or_document', question='Is the job title of %s really Senior Analyst now?' % EID['noor'], entities=[EID['noor']])]))
# sequence: merge with the operator's words, resolve, undo, resolve again
MERGE_EV = [dict(kind='operator_statement', wording='yes, it is the same Iris', said_at='2026-12-02')]
pair('seq-merge/01-merge', dict(idempotency_key='fx-merge-0002', confirm=True, operations=[dict(op='merge', a=EID['irisA'], b=EID['irisB'], reason='confirmed', evidence=MERGE_EV)], logged_at='2026-12-02T09:12', **BY),
     dict(status='committed', revision=4, replayed=False, ids_final=True, results=[dict(index=0, op='merge', action='created', review='<id:w>', statement=SID[('link', 'iris')])], conflicts=[], warnings=[]))
irisM = dict(irisG, label='high', identity=dict(status='accepted_group', links=[SID[('link', 'iris')]]))
pair('seq-merge/02-resolve-after-merge', dict(texts=['iris valdéz'], kind='person', meeting_date='2026-12-01'),
     dict(revision=4, results=[dict(text='iris valdéz', kind='person', suggested_action='use', new_entity_hint=False, candidates=[dict(irisM, reasons=[r for r in irisG['reasons'] if r['signal'] != 'candidate_link'] + [dict(signal='accepted_identity', detail=dict(review='accepted'), basis='declared', evidence=[dict(type='statement', id=SID[('link', 'iris')])])])])]))
pair('seq-merge/03-undo', dict(idempotency_key='fx-undo-0001', confirm=True, operations=[dict(op='undo', change_set=4)], logged_at='2026-12-02T09:13', **BY),
     dict(status='committed', revision=5, replayed=False, ids_final=True, results=[dict(index=0, op='undo', action='created', undo_of=4)], conflicts=[], warnings=[]))
pair('seq-merge/04-resolve-after-undo', dict(texts=['iris valdéz'], kind='person', meeting_date='2026-12-01'),
     dict(revision=5, results=[dict(text='iris valdéz', kind='person', suggested_action='ask_operator', new_entity_hint=False, candidates=[irisG])]))
# the March scenario of the peer review
M = lambda n: dict(key=dict(ns='march', key=n), create=dict(kind='person'))
mev = lambda d, w: [dict(kind='operator_statement', wording=w, said_at=d)]
write('march/01-import.request.json', dict(idempotency_key='march-01-import', confirm=True, logged_at='2026-02-01T09:00', logged_by='other', tool='cervello_remember',
    evidence=mev('2026-02-01', 'import: P reports to A'), operations=[dict(op='relate', ref='$a', subject=M('P'), predicate='reports_to', object=M('A'), basis='declared', certainty='firm',
    valid={'from': dict(precision='day', date='2026-01-01'), 'to': dict(precision='last_seen', date='2026-02-01'), 'said_at': '2026-02-01'}), dict(op='assert', subject=M('B'), predicate='name', value=dict(text='B'), basis='declared'),
    dict(op='assert', subject=M('C'), predicate='name', value=dict(text='C'), basis='declared')]))
write('march/02-correction.request.json', dict(idempotency_key='march-02-correct', confirm=True, logged_at='2026-03-01T09:00', logged_by='claude', tool='cervello_remember',
    evidence=mev('2026-03-01', 'P reports to B, not A'), operations=[dict(op='correct', ref='$s2', target='{{march-01.results[0].statement}}', range='whole', replacement=dict(subject=M('P'), predicate='reports_to',
    value=dict(entity=M('B')), basis='declared', certainty='firm', valid={'from': dict(precision='day', date='2026-01-01'), 'to': dict(precision='last_seen', date='2026-03-01'), 'said_at': '2026-03-01'}))]))
write('march/03-move.request.json', dict(idempotency_key='march-03-move', confirm=True, logged_at='2026-03-10T09:00', logged_by='claude', tool='cervello_remember',
    evidence=mev('2026-03-10', 'P moved to C on March 5'), operations=[dict(op='relate', subject=M('P'), predicate='reports_to', object=M('C'), basis='declared', certainty='firm',
    valid={'from': dict(precision='day', date='2026-03-05'), 'to': dict(precision='last_seen', date='2026-03-10'), 'said_at': '2026-03-10'}),
    dict(op='retract', target='{{march-02.results[0].statement}}', range={'from': '2026-03-05', 'to': None}, reason='moved to C')]))
write('march/04a-undo.request.json', dict(idempotency_key='march-04-undo', confirm=True, logged_at='2026-03-15T09:00', logged_by='claude', tool='cervello_remember', operations=[dict(op='undo', change_set=2)]))
write('march/04a-undo.response.json', dict(status='confirmation_required', revision=3, requests=[dict(op_index=0, code='dependents', needs='acknowledge_dependents_and_restore_limits',
    dependents=[dict(revision=3, reason='retracts_statement')],
    overlaps=[dict(retraction='{{march-02.results[0].retraction}}', statement='{{march-01.results[0].statement}}', later_revision=3, **{'range': {'from': '2026-03-05', 'to': None}})],
    question='Revision 3 acts on a statement written by revision 2 and overlaps the restoration of the earlier manager from 2026-03-05. Restore only before that date?')]))
write('march/04b-undo.request.json', dict(idempotency_key='march-04-undo-limited', confirm=True, logged_at='2026-03-15T09:00', logged_by='claude', tool='cervello_remember', acknowledge_dependents=[3],
    evidence=mev('2026-03-15', 'undo the correction, but P stays with C from March 5'),
    operations=[dict(op='undo', change_set=2, restore_limits=[dict(retraction='{{march-02.results[0].retraction}}', **{'range': {'from': None, 'to': '2026-03-05'}})])]))
write('march/04b-undo.response.json', dict(status='committed', revision=4, replayed=False, ids_final=True, results=[dict(index=0, op='undo', action='created', undo_of=2, restored=[dict(retraction='<id:x>', **{'range': {'from': None, 'to': '2026-03-05'}})], voided_evidence=2)], conflicts=[], warnings=[]))
for n, rv in [('01-import', 1), ('02-correction', 2), ('03-move', 3)]:
    pass
write('march/01-import.response.json', dict(status='committed', revision=1, replayed=False, ids_final=True, results=[dict(index=0, op='relate', action='created', ref='$a', statement='<id:s>', entities=['<id:e>', '<id:e>'], mentions=[]), dict(index=1, op='assert', action='created', statement='<id:s>', entities=['<id:e>'], mentions=[]), dict(index=2, op='assert', action='created', statement='<id:s>', entities=['<id:e>'], mentions=[])], conflicts=[], warnings=[]))
write('march/02-correction.response.json', dict(status='committed', revision=2, replayed=False, ids_final=True, results=[dict(index=0, op='correct', action='created', ref='$s2', retraction='<id:x>', statement='<id:s>', entities=[], mentions=[])], conflicts=[], warnings=[]))
write('march/03-move.response.json', dict(status='committed', revision=3, replayed=False, ids_final=True, results=[dict(index=0, op='relate', action='created', statement='<id:s>', entities=[], mentions=[]), dict(index=1, op='retract', action='created', retraction='<id:x>')], conflicts=[], warnings=[]))
EXP = {1: ['a possible'] * 4, 2: ['b supported', 'b possible', 'b possible', 'b possible'], 3: ['b supported', 'b possible', 'c supported', 'c supported'],
       4: ['a possible', 'a possible', 'c supported', 'c supported']}
write('march/queries.json', dict(about='the FULL visible reports_to set of P at every (valid date, revision); harness finds ids through entity_key (namespace march). Verified by march-scenario.sql',
    known_as_of={'1': '2026-02-02', '2': '2026-03-02', '3': '2026-03-12', '4': 'now'},
    queries=[dict(valid_on=d, revision=r, expect_visible=[x.split()[0].upper() + ' ' + x.split()[1] for x in [EXP[r][i]]])
             for r in (1, 2, 3, 4) for i, d in enumerate(['2026-02-15', '2026-03-04', '2026-03-05', '2026-03-06'])]))

# ---- imports
def count_rows(rows): return len(rows)
write('repo-1/org/org_chart.json', DOC1); write('repo-2/org/org_chart.json', DOC2)
write('import-org-1.request.json', dict(import_key='org-2026-10-12', dry_run=False, repo_path='org/org_chart.json', expected_sha256=sha(json.dumps(DOC1, indent=2, ensure_ascii=False) + '\n'),
      complete_scopes=['alpha'], operator=OPERATOR, logged_by='other', logged_at='2026-12-02T09:00'))
write('import-org-1.response.json', dict(status='committed', revision=2, imports=[
    dict(scope='chart:alpha', **{'import': imp_a}, observed_on='2026-10-12', complete=True, source_diff=dict(added=7, removed=0, changed=0, unchanged=0, ambiguous=0), resolved_diff=dict(statements_added=57, evidence_added=0, retractions_added=0, candidate_links_added=0)),
    dict(scope='chart:beta', **{'import': imp_b}, observed_on='2026-10-12', complete=False, source_diff=dict(added=7, removed=0, changed=0, unchanged=0, ambiguous=0), resolved_diff=dict(statements_added=58, evidence_added=0, retractions_added=0, candidate_links_added=2))],
    entities=dict(person=14, org_unit=6), operator=EID['tomasB'], candidate_links=2))
write('import-org-2.request.json', dict(import_key='org-2026-11-20', dry_run=False, repo_path='org/org_chart.json', expected_sha256=sha(json.dumps(DOC2, indent=2, ensure_ascii=False) + '\n'),
      complete_scopes=['alpha'], logged_by='other', logged_at='2026-12-02T09:12'))
write('import-org-2.response.json', dict(status='committed', revision=5, imports=[
    dict(scope='chart:alpha', **{'import': '<id:i>'}, observed_on='2026-11-20', complete=True, source_diff=dict(added=1, removed=1, changed=1, unchanged=5, ambiguous=0), resolved_diff=dict(statements_added=8, evidence_added=43, retractions_added=7, candidate_links_added=0)),
    dict(scope='chart:beta', **{'import': '<id:i>'}, observed_on='2026-11-20', complete=False, source_diff=dict(added=0, removed=1, changed=0, unchanged=6, ambiguous=0), resolved_diff=dict(statements_added=0, evidence_added=44, retractions_added=0, candidate_links_added=0))],
    entities=dict(person=1, org_unit=0), operator=None, candidate_links=0))
D1 = ('---\ntype: person\nname: Iris Valdez\naliases: [Iris V.]\norg: Analytics\nrole_in_my_world: Invented analytics lead\ntags: [analytics, weekly]\nupdated: 2026-09-30\ntier: 2\nmigrated_from: legacy/invented-note-1\n---\n'
      '## Chi è\nInvented sentence one about the person.\n\n## Collegamenti\nWorks with the invented desk.\n\n## Timeline\n\n## Da ricordare\nPrefers invented written briefs.\n')
D2 = ('---\ntype: person\nname: Fred Okoye\norg: Elsewhere\nrole_in_my_world: Invented contact\ntags: [external]\nupdated: 2026-10-05\ntier: 3\nmigrated_from: legacy/invented-note-2\n---\n'
      '## Chi è\nInvented sentence two.\n\n## Da ricordare\nInvented reminder.\n')
for fn, body in [('iris-valdez.md', D1), ('fred-okoye.md', D2)]:
    os.makedirs(os.path.join(HERE, 'repo-1/map/people'), exist_ok=True); open(os.path.join(HERE, 'repo-1/map/people', fn), 'w', encoding='utf-8').write(body)
write('import-dossiers.request.json', dict(import_key='dossiers-2026-12-02', observed_on='2026-12-02', complete=False, repo_dir='map/people', logged_by='other', logged_at='2026-12-02T09:10'))
write('import-dossiers.response.json', dict(status='committed', revision=4, files=2, entities=2, statements=17, candidate_links=2, skipped=[]))

# ---- head
write('head.response.json', dict(revision=3, schema_version=1, counts={t: len(T[t]) for t in T}))
print('seed rows:', {t: len(T[t]) for t in T}); print('alpha statements:', nA + 1, 'beta:', nB + 2 - 0)
