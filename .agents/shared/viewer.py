"""Live, read-only view of every worker, Gemini, Codex and delegated Claude runs alike, for the human. The lead
never calls it. This is the macOS and Linux version: Windows has a native one, in guide-workers/viewer, which reads
the same records. A change to what a backend records goes in both.

    double-click guide-workers/scripts/viewer.command (macOS),
    or: python viewer.py [--port 7380] [--no-browser] [--gemini-db <state.sqlite3>]
    It opens http://localhost:7380 and runs until its console window is closed.

Each worker skill brings a `scripts/viewer_source.py` that reads its own records and gives the viewer its workers,
their events in one shared form, its account usage, and its pin list. The viewer finds them in this repo's
.agents/skills, from its own real path, and in viewer_sources/ beside it for sources of no skill: claude.py lists the
Claude Code runs another Claude session started, such as the delegate-to-<name> skills' runs. A source that fails to load or read is reported, and the others still show.
Binds to 127.0.0.1 only. Its one write is a source's pin list: pinned workers are never deleted after 7 days.
"""
import argparse
import importlib.util
import json
import sys
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

SKILLS_DIR = Path(__file__).resolve().parents[1] / "skills"
# Sources that belong to no worker skill, such as Claude runs delegated by another Claude session.
SHARED_SOURCES_DIR = Path(__file__).resolve().parent / "viewer_sources"
SOURCES = {}  # key ("gemini", "codex") -> module
LOAD_ERRORS = []
SHOW_USAGE = False  # the bar at the bottom with each account's usage


def load_sources():
    skill_sources = [(path.parents[1].name.removesuffix("-workers"), path)
                     for path in sorted(SKILLS_DIR.glob("*/scripts/viewer_source.py"))]
    shared_sources = [(path.stem, path) for path in sorted(SHARED_SOURCES_DIR.glob("*.py"))]
    for key, path in skill_sources + shared_sources:
        sys.path.insert(0, str(path.parent))  # its sibling modules (broker.py, codex_runs.py)
        try:
            spec = importlib.util.spec_from_file_location(f"viewer_source_{key.replace('-', '_')}", path)
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            SOURCES[key] = module
        except Exception as exc:  # one broken source must not hide the others
            LOAD_ERRORS.append(f"{key}: {exc}")


def split_id(task):
    key, _, local = task.partition(":")
    return SOURCES[key], local


def all_tasks():
    tasks, errors = [], list(LOAD_ERRORS)
    for key, source in SOURCES.items():
        try:
            tasks += [{**task, "id": f"{key}:{task['id']}", "source": source.NAME} for task in source.tasks()]
        except Exception as exc:
            errors.append(f"{source.NAME}: {exc}")
            sys.stderr.write(f"{source.NAME}: {exc}\n")
    return {"tasks": tasks, "errors": errors}


def all_usage():
    out = []
    for source in SOURCES.values():
        try:
            out.append({"source": source.NAME, **source.usage()})
        except Exception as exc:
            out.append({"source": source.NAME, "groups": None, "error": str(exc), "at": None})
    return out


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def send(self, code, body, ctype):
        raw = body.encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self):
        url = urlparse(self.path)
        q = parse_qs(url.query)
        try:
            if url.path == "/":
                self.send(200, PAGE.replace("__SHOW_USAGE__", json.dumps(SHOW_USAGE)), "text/html; charset=utf-8")
            elif url.path == "/api/usage":
                self.send(200, json.dumps(all_usage()), "application/json")
            elif url.path == "/api/tasks":
                self.send(200, json.dumps(all_tasks()), "application/json")
            elif url.path == "/api/events":
                source, task = split_id(q["task"][0])
                self.send(200, json.dumps(source.events(task, int(q.get("after", ["0"])[0]))), "application/json")
            else:
                self.send(404, "not found", "text/plain")
        except Exception as exc:
            sys.stderr.write(f"{url.path}: {exc}\n")
            self.send(503, json.dumps({"error": str(exc)}), "application/json")

    def do_POST(self):
        # The only write: a source's pin list. Same-origin JSON only, so another web page cannot pin or unpin
        # through the browser.
        origin = self.headers.get("Origin", "")
        if urlparse(self.path).path != "/api/pin" or not origin.startswith(("http://localhost:", "http://127.0.0.1:")) \
                or self.headers.get("Content-Type") != "application/json":
            self.send(403, "forbidden", "text/plain")
            return
        try:
            body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))))
            source, task = split_id(str(body["task"]))
            source.set_pin(task, bool(body["pinned"]))
            self.send(200, json.dumps({"pinned": bool(body["pinned"])}), "application/json")
        except (KeyError, ValueError, OSError) as exc:
            self.send(400, json.dumps({"error": str(exc)}), "application/json")


PAGE = r"""<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Workers</title>
<style>
:root{--bg:#f7f7f5;--panel:#fff;--ink:#1d1d1b;--dim:#76766f;--line:#e4e4df;--accent:#2f6fde;--ok:#1f8a4c;--warn:#b7791f;--bad:#c53030;--code:#f1f1ee}
@media (prefers-color-scheme:dark){:root{--bg:#141413;--panel:#1c1c1a;--ink:#ecece8;--dim:#93938b;--line:#2c2c29;--accent:#6ea0ff;--ok:#4cc27e;--warn:#e0a84a;--bad:#f07070;--code:#24241f}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--ink);font:14px/1.5 system-ui,-apple-system,Segoe UI,sans-serif;height:100vh;display:flex}
#pick{display:flex;align-items:center;gap:6px;font:inherit;font-weight:600;font-size:15px;color:var(--ink);background:transparent;border:1px solid var(--line);border-radius:8px;padding:4px 10px;cursor:pointer;max-width:100%;text-align:left}
@media (hover:hover){#pick:hover{background:var(--bg)}}#pick .name{overflow-wrap:anywhere}#pick .caret{color:var(--dim);font-size:11px}
#menu{position:fixed;inset:auto;top:52px;left:12px;margin:0;padding:6px;width:min(380px,calc(100vw - 24px));max-height:70vh;overflow:auto;background:var(--panel);color:var(--ink);border:1px solid var(--line);border-radius:10px;box-shadow:0 8px 28px rgb(0 0 0/.18)}
.task{padding:7px 10px;border-radius:7px;cursor:pointer}.task:hover{background:var(--bg)}
.fin{margin-top:4px;border-top:1px solid var(--line);padding-top:4px}.fin>summary{cursor:pointer;padding:6px 10px;font-size:12px;color:var(--dim);text-transform:uppercase;letter-spacing:.04em}
.none{padding:6px 10px}.pin{font-size:11px;margin-right:4px}.errors{padding:6px 10px;font-size:12px;color:var(--bad);white-space:pre-wrap}
.task.sel{background:color-mix(in srgb,var(--accent) 12%,transparent)}.task>b{display:block;font-weight:600;overflow-wrap:anywhere}
.meta{color:var(--dim);font-size:12px}.dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:6px;background:var(--dim)}
.dot.live{background:var(--ok);box-shadow:0 0 0 3px color-mix(in srgb,var(--ok) 25%,transparent)}.dot.wait{background:var(--warn)}.dot.fail{background:var(--bad)}
main{flex:1;display:flex;flex-direction:column;min-width:0}
/* A worker reads the same in the header and in the switcher, by rank: its name; then its source, model and
   status (.facts); then where it runs and what it has spent (.details). Everything wraps, nothing is truncated. */
.facts{display:flex;flex-wrap:wrap;align-items:center;gap:4px 10px;min-width:0}
.source{font-size:11px;font-weight:600;letter-spacing:.04em;text-transform:uppercase;color:var(--dim)}
.model{font:12px/1.4 ui-monospace,Consolas,monospace;color:var(--ink);background:var(--code);border:1px solid var(--line);border-radius:6px;padding:2px 7px;overflow-wrap:anywhere}
.state{font-size:12px;color:var(--dim)}
.details{display:flex;flex-wrap:wrap;gap:2px 16px;font-size:12px;color:var(--dim)}.details:empty{display:none}
.details .path{font-family:ui-monospace,Consolas,monospace;overflow-wrap:anywhere;min-width:0}
.task .facts{margin:4px 0 3px 14px}.task .details{padding-left:14px}
header{padding:8px 12px 7px;border-bottom:1px solid var(--line);background:var(--panel);display:flex;flex-direction:column;gap:5px}
header .top{display:flex;flex-wrap:wrap;align-items:center;gap:8px 12px}
header .controls{margin-left:auto;display:flex;flex-wrap:wrap;gap:2px 14px}
#sub{padding-left:11px}
/* Wide: name, facts and checkboxes on one line, details below. Below 780px they no longer fit on one
   line: name and facts share a line while they fit, then details, then the checkboxes. */
@media (max-width:779px){header{flex-flow:row wrap;align-items:center;gap:5px 12px}header .top{display:contents}
 #sub,header .controls{flex-basis:100%}header .controls{order:1;margin-left:0;padding-left:11px}}
@media (max-width:479px){#facts{padding-left:11px}}
label{color:var(--dim);font-size:12px;user-select:none}
#feed{flex:1;overflow:auto;padding:12px 20px 100px}
#chin[hidden]{display:none}#chin{flex:none;display:flex;align-items:center;padding:6px 14px;border-top:1px solid var(--line);background:var(--panel);font-size:12px;color:var(--dim)}
#usage{display:grid;grid-template-columns:repeat(3,auto);justify-content:start;gap:2px 24px;cursor:default}#usage>span{display:flex;gap:10px;white-space:nowrap}#usage>.group{opacity:.6}
/* One line per group needs about 560px. Below 600px, each group's name gets its own line with Session
   and Week side by side under it; below 440px, Session and Week stack too. */
@media (max-width:599px){#usage{grid-template-columns:repeat(2,auto)}#usage>.group{grid-column:1/-1}
 #usage>.group:not(:first-child){margin-top:6px}#usage>span:nth-child(3n+2){padding-left:12px}}
@media (max-width:439px){#usage{grid-template-columns:auto;gap:1px 0}#usage>span:empty{display:none}
 #usage>span:not(.group){padding-left:12px}#usage>span>span:first-child{min-width:52px}}
.ev{margin:6px 0;padding:8px 12px;border-radius:8px;background:var(--panel);border:1px solid var(--line);white-space:pre-wrap;word-break:break-word}
.ev .k{font-size:11px;text-transform:uppercase;letter-spacing:.05em;color:var(--dim);margin-right:8px}
.ev.thought{background:transparent;border:none;padding:6px 2px;font-size:14.5px}
.acts{margin:4px 0 8px;border:1px solid var(--line);border-radius:8px;background:var(--panel)}
.acts>summary{cursor:pointer;padding:6px 12px;font-size:12.5px;color:var(--dim);list-style-position:inside;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
.acts>summary .n{font-weight:600;color:var(--ink);margin-right:6px}
.acts>summary code{font-family:ui-monospace,Consolas,monospace;font-size:12px;background:var(--code);padding:1px 6px;border-radius:5px;margin-right:4px}
.acts>summary code.failed{color:var(--bad)}.acts>summary code.req{color:var(--warn)}
.acts>.body{padding:0 8px 6px}.acts .ev{margin:4px 0}
.ev.message{border-left:3px solid var(--accent)}
.ev.prompt{border-left:3px solid var(--warn);background:color-mix(in srgb,var(--warn) 8%,var(--panel))}
.ev.cmd code{font-family:ui-monospace,Consolas,monospace;font-size:12.5px}
.ev details{margin-top:6px}.ev pre{margin:6px 0 0;padding:8px;background:var(--code);border-radius:6px;overflow:auto;max-height:320px;font:12px/1.45 ui-monospace,Consolas,monospace}
.st{font-size:11px;padding:1px 6px;border-radius:9px;margin-left:6px;border:1px solid var(--line)}
.st.completed{color:var(--ok)}.st.failed{color:var(--bad)}.st.in_progress{color:var(--warn)}
.ev.file{padding:4px 12px;font-size:12.5px}.ev.req{font-size:12.5px}.ev.sys{font-size:12px;color:var(--dim);background:transparent;border:none;padding:2px 12px}
.time{float:right;color:var(--dim);font-size:11px;margin-left:8px}
.empty{color:var(--dim);padding:40px;text-align:center}
</style></head><body>
<div id="menu" popover><div id="tasks"></div></div>
<main><header><div class="top"><button id="pick" popovertarget="menu" title="Switch worker"><span id="pdot" class="dot"></span><span class="name" id="title">Workers</span><span class="caret">▾</span></button>
<span id="facts" class="facts"></span>
<span class="controls"><label title="Show the worker's thinking. Untick to see only its messages and actions."><input type="checkbox" id="thoughts" checked> thoughts</label>
<label title="Scroll to new activity as it arrives. Scrolling up pauses it until you are back at the bottom."><input type="checkbox" id="follow" checked> follow</label>
<label title="Keep this worker and its transcript. Unpinned workers are deleted 7 days after their last message."><input type="checkbox" id="keep"> do not delete after 7 days</label></span></div>
<div id="sub" class="details"></div></header>
<div id="feed"><div class="empty">Live view of the Gemini, Codex and delegated Claude workers. Read-only.</div></div>
<footer id="chin" hidden><span>Reading usage…</span></footer></main>
<script>
const $=s=>document.querySelector(s);let sel=null,after=0,tools={},list=[],lastMsg=null,lastThought=null;
const ago=ts=>{if(!ts)return'';const s=Math.round(Date.now()/1000-ts);return s<60?s+'s ago':s<3600?Math.round(s/60)+'m ago':s<86400?Math.round(s/3600)+'h ago':Math.round(s/86400)+'d ago'};
const hhmm=ts=>new Date(ts*1000).toLocaleTimeString([], {hour:'2-digit',minute:'2-digit',second:'2-digit'});
function el(tag,cls,text){const e=document.createElement(tag);if(cls)e.className=cls;if(text!=null)e.textContent=text;return e}
function dot(t){const d=el('span','dot');if(t.is_live)d.classList.add('live');else if(t.status==='waiting'||t.status==='needs_resume')d.classList.add('wait');else if(/fail|error|interrupted/.test(t.turn_status||''))d.classList.add('fail');return d}
let finOpen=false,keepBusy=false;
async function loadTasks(){let got;try{got=await (await fetch('/api/tasks')).json()}catch(e){$('#sub').textContent='viewer not reachable';return}
 if(!Array.isArray(got.tasks)){$('#sub').textContent='cannot read workers: '+(got.error||'unknown error');return}list=got.tasks;
 if(!list.length){$('#title').textContent='No workers yet'}
 const box=$('#tasks');box.textContent='';list.sort((a,b)=>(b.is_live-a.is_live)||((b.last_ts||0)-(a.last_ts||0)));
 if(!sel&&list.length)pick(list[0].id);
 if(got.errors&&got.errors.length)box.append(el('div','errors',got.errors.join('\n')));
 const done=list.filter(t=>t.is_finished);let fin=null;
 if(done.length){fin=el('details','fin');fin.open=finOpen;fin.ontoggle=()=>{finOpen=fin.open};fin.append(el('summary',null,`Finished (${done.length})`))}
 for(const t of list){const d=el('div','task'+(t.id===sel?' sel':''));d.onclick=()=>{$('#menu').hidePopover();if(t.id!==sel)pick(t.id)};const b=el('b');b.append(dot(t));if(t.pinned)b.append(el('span','pin','📌'));b.append(t.name);d.append(b);
  const facts=el('div','facts');facts.append(...workerFacts(t,[t.turn&&`${t.turn} ${t.turn_status||''}`.trim(),ago(t.last_ts)]));
  const details=el('div','details');details.append(...workerDetails(t,true));d.append(facts,details);(t.is_finished?fin:box).append(d)}
 if(fin){if(done.length===list.length)box.append(el('div','meta none','No active workers'));box.append(fin)}
 const t=list.find(x=>x.id===sel);if(t){$('#title').textContent=t.name;if(!keepBusy)$('#keep').checked=!!t.pinned;$('#pdot').replaceWith(Object.assign(dot(t),{id:'pdot'}));
  $('#facts').replaceChildren(...workerFacts(t));$('#sub').replaceChildren(...workerDetails(t))}}
// The pieces a worker shows in the header and in the switcher. The switcher adds the turn and the
// time since the last event to the status, and names the folder (its full path in the tooltip).
function workerFacts(t,more=[]){const out=[el('span','source',t.source)];if(t.model)out.push(el('span','model',t.model));
 out.push(el('span','state',[t.status,...(t.tags||[]),...more].filter(Boolean).join(' · ')));return out}
function workerDetails(t,short){const out=[],figure=(value,unit)=>el('span',null,value+' '+unit);
 if(t.workdir){const p=el('span','path',short?t.workdir.split(/[\\/]/).filter(Boolean).pop():t.workdir);if(short)p.title=t.workdir;out.push(p)}
 if(t.tokens)out.push(figure(tokenCount(t.tokens),'tokens'));
 if(t.context)out.push(figure(Math.round(100*t.context.used/t.context.size)+'%','context'));return out}
// A Codex turn often spends tens of thousands of tokens, which would read 0.0M.
const tokenCount=n=>n<1e5?Math.round(n/1e3)+'K':(n/1e6).toFixed(1)+'M';
function pick(id){sel=id;after=0;tools={};lastMsg=lastThought=group=null;$('#feed').textContent='';loadTasks();poll()}
function card(cls,kind,text,ts){const e=el('div','ev '+cls);if(ts)e.append(el('span','time',hhmm(ts)));e.append(el('span','k',kind));if(text!=null)e.append(document.createTextNode(text));return e}
function add(e){$('#feed').append(e)}
// Follow: after each poll, jump to the end unless the user has scrolled up since the last
// jump (the view sits above where it was left). Scrolling back near the end resumes it.
// Content that grows in place (streamed text, output) leaves the position alone, so it is followed too.
let leftAt=0;
function atBottom(){const f=$('#feed');return f.scrollHeight-f.scrollTop-f.clientHeight<120}
function follow(force){const f=$('#feed');if(!$('#follow').checked)return;
 if(!force&&f.scrollTop<leftAt-10&&!atBottom())return;f.scrollTop=f.scrollHeight;leftAt=f.scrollTop}
// Tool calls, edits and requests between two pieces of text share one collapsible group.
// Only the current group (nothing written after it yet) stays open.
let group=null;
const short=s=>{s=(s||'').replace(/^\/([A-Za-z]:)/,'$1').replace(/\s+/g,' ').trim();return s.length>70?s.slice(0,67)+'…':s};
function closeGroup(){if(group){group.open=false;group=null}}
function inGroup(e,label,cls){if(!group){group=el('details','acts');group.open=true;group._n=0;
  const s=el('summary');group._count=el('span','n');s.append(group._count);group._chips=el('span');s.append(group._chips);group.append(s);
  group._body=el('div','body');group.append(group._body);add(group)}
 group._n++;group._count.textContent=group._n+(group._n>1?' actions':' action');
 const chip=el('code',cls||null,short(label));group._chips.append(chip);
 group._body.append(e);
 return chip}
function grow(c,text){c._raw=(c._raw||'')+(text||'');c.lastChild.textContent=c._raw.trim()}
// Gemini streams a message or a thought in pieces, which grow one card. Codex sends each one whole (is_whole),
// so each gets its own card.
function render(ev){const d=ev.data,k=ev.kind;
 if(k!=='message'||d.is_whole)lastMsg=null;if(k!=='thought'||d.is_whole)lastThought=null;
 if(k==='turn_started'||k==='steer'){closeGroup();// The full prompt when the source has it, else the broker's 500-byte preview, marked when cut.
  const c=card('prompt',k==='steer'?'lead steers':'lead · '+ev.turn,d.prompt||d.prompt_preview||'',ev.ts);
  if(d.prompt_cut)c.append(el('span','meta','… (cut: the broker keeps the first 500 bytes; the worker got the whole prompt)'));add(c);return}
 if(k==='thought'){closeGroup();if(lastThought){grow(lastThought,d.text);return}const c=card('thought','thinking','',ev.ts);grow(c,d.text);c.hidden=!$('#thoughts').checked;lastThought=c;add(c);return}
 if(k==='message'){closeGroup();if(lastMsg){grow(lastMsg,d.text);return}lastMsg=card('message','worker','',ev.ts);grow(lastMsg,d.text);add(lastMsg);return}
 if(k==='tool_call'||k==='tool_update'){let t=tools[d.tool_call_id];
  if(!t){const label=d.command||d.title||d.name;t=card('cmd',d.kind==='execute'?'run':d.kind||d.name,null,ev.ts);t.append(el('code',null,label));t._st=el('span','st');t.append(t._st);tools[d.tool_call_id]=t;t._chip=inGroup(t,label)}
  if(d.status){t._st.textContent=d.status.replace('_',' ');t._st.className='st '+d.status;if(d.status==='failed')t._chip.classList.add('failed')}
  if(d.output_preview&&!t._out){const det=el('details');det.append(el('summary','meta','output'));t._out=el('pre',null,d.output_preview);det.append(t._out);t.append(det)}
  else if(d.output_preview)t._out.textContent=d.output_preview;return}
 if(k==='file_change'){const p=(d.path||'').replace(/^\/([A-Za-z]:)/,'$1');inGroup(card('file','changed',p,ev.ts),'changed '+p.split(/[\\/]/).pop());return}
 if(k==='request_opened'){inGroup(card('req','asks '+(d.kind||'request'),d.what||'',ev.ts),'asks: '+(d.what||d.kind||'request'),'req');return}
 if(k==='request_resolved'){const o=(d.decision&&(d.decision.option_id||(d.decision.outcome||{}).optionId))||d.status;inGroup(card('req','answered',`${o} by ${(d.decision||{}).by||'?'}`,ev.ts),`${o} by ${(d.decision||{}).by||'?'}`,'req');return}
 if(k==='turn_completed'){closeGroup();const u=d.usage||{};add(card('sys','turn',`${d.status||''} · ${d.stop_reason||''}${u.totalTokens?' · '+tokenCount(u.totalTokens)+' tokens':''}`,ev.ts));return}
 add(card('sys',k.replace('_',' '),d.reason||d.action||'',ev.ts))}
async function poll(){if(!sel)return;const id=sel;try{const evs=await (await fetch(`/api/events?task=${encodeURIComponent(id)}&after=${after}`)).json();
 if(id!==sel||!Array.isArray(evs))return;const first=after===0;for(const ev of evs){render(ev);after=ev.seq}
 if(evs.length)follow(first)}catch(e){}}
// The header's height varies with wrapping, so the switcher opens just below wherever it ends.
$('#menu').addEventListener('beforetoggle',e=>{if(e.newState!=='open')return;const top=Math.round($('header').getBoundingClientRect().bottom+6);
 Object.assign(e.target.style,{top:top+'px',maxHeight:Math.max(200,innerHeight-top-12)+'px'})});
$('#follow').addEventListener('change',e=>{if(e.target.checked)follow(true)});
$('#thoughts').onchange=e=>document.querySelectorAll('.ev.thought').forEach(t=>t.hidden=!e.target.checked);
$('#keep').onchange=async e=>{if(!sel)return;keepBusy=true;const want=e.target.checked;
 try{const r=await fetch('/api/pin',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({task:sel,pinned:want})});if(!r.ok)throw 0}
 catch(_){e.target.checked=!want;$('#sub').textContent='could not save the pin'}
 keepBusy=false;loadTasks()};
// Usage, one line per quota group: Antigravity's (Gemini models, Claude and GPT models, Argon), then Codex's.
// A line reads: group name (dimmed), then Session (the 5-hour window) and Week, each with percentage used,
// reset time ("00:00", or "Fri. 06:00" when not today), time left. Hovering a group name shows when its
// source last read it. The three columns line up across lines; a group without a window leaves its cell empty.
const two=n=>String(n).padStart(2,'0');
function resets(iso){const t=new Date(iso),now=new Date(),s=Math.max(0,(t-now)/1000);
 const d=Math.floor(s/86400),h=Math.floor(s%86400/3600),m=Math.floor(s%3600/60);
 const clock=two(t.getHours())+':'+two(t.getMinutes());
 const at=t.toDateString()===now.toDateString()?clock:t.toLocaleDateString('en-US',{weekday:'short'})+'. '+clock;
 return `${at} (${d?`${d}d ${h}h`:h?`${h}h${two(m)}`:`${m}m`})`}
function quota(label,b){const q=el('span');q.append(el('span',null,label),el('b',null,Math.round(100*(1-(b.remaining_fraction??1)))+'%'));
 if(b.reset_time)q.append(el('span',null,resets(b.reset_time)));return q}
async function loadUsage(){let sources;try{sources=await (await fetch('/api/usage')).json()}catch(e){return}
 if(!Array.isArray(sources))return;const box=el('span');box.id='usage';
 for(const u of sources)for(const g of u.groups||[]){const by=w=>(g.buckets||[]).find(b=>b.window===w);
  const name=el('span','group',g.name);if(u.at)name.title=`${u.source}, updated ${ago(u.at)}`;
  box.append(name,by('5h')?quota('Session',by('5h')):el('span'),by('weekly')?quota('Week',by('weekly')):el('span'))}
 if(!box.children.length){box.textContent=sources.some(u=>u.error)?'Usage unavailable':'Reading usage…';
  box.title=sources.filter(u=>u.error).map(u=>`${u.source}: ${u.error}`).join('\n')}
 $('#chin').replaceChildren(box)}
loadTasks();setInterval(poll,1500);setInterval(loadTasks,4000);
if(__SHOW_USAGE__){$('#chin').hidden=false;loadUsage();setInterval(loadUsage,30000)}
</script></body></html>"""


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=7380)
    ap.add_argument("--no-browser", action="store_true")
    ap.add_argument("--gemini-db", help="the Gemini broker's state.sqlite3, when the automatic search picks the wrong one")
    a = ap.parse_args()
    url = f"http://localhost:{a.port}"
    try:
        server = ThreadingHTTPServer(("127.0.0.1", a.port), Handler)
    except OSError:
        from urllib.request import urlopen
        try:
            urlopen(f"http://127.0.0.1:{a.port}/api/tasks", timeout=2).read()
        except Exception:
            sys.stderr.write(f"port {a.port} is taken by another program; pass --port\n")
            return 1
        print(f"The viewer is already running at {url}")
        if not a.no_browser:
            webbrowser.open(url)
        return 0
    load_sources()
    print(f"Workers viewer at {url} (read-only). Close this window or press Ctrl+C to stop.")
    for source in SOURCES.values():
        source.configure(vars(a))
        if SHOW_USAGE:
            source.start()  # a source starts only its usage reading
        print(f"{source.NAME}: {source.describe()}")
    for error in LOAD_ERRORS:
        print(f"not loaded: {error}")
    if not a.no_browser:
        webbrowser.open(url)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
