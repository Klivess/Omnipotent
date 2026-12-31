"""The pages the helper is tried on. Each stands for a way real sites build their forms, not for a site."""

SIGNUP = """<!doctype html><title>Sign up</title><style>
.pop{position:absolute;background:#fff;border:1px solid #999;opacity:0;transition:opacity .15s,transform .15s;transform:translateY(-8px)}
.pop.in{opacity:1;transform:none}.row{padding:4px}.hid{position:absolute;opacity:0;width:1px;height:1px}
</style><h1>Create account</h1><form id=f onsubmit="event.preventDefault();document.title='SUBMITTED'">
<p><label for=em>Email address *</label><input id=em name=email type=email required>
<p><label>Password <input id=pw type=password name=pass required></label>
<div><div>First name</div><input id=fn name=x1></div>
<p><input id=ph placeholder="Phone number" type=tel>
<p><label for=bio>About you</label><textarea id=bio></textarea>
<p><span id=edl>Introduction</span><div id=ed contenteditable=true role=textbox aria-labelledby=edl style="border:1px solid;min-height:20px"></div>
<p><label for=dob>Date of birth</label><input id=dob type=date>
<p><label><input id=tos type=checkbox required class=hid><span style="padding:4px;border:1px solid">I accept the terms</span></label>
<p><span role=switch id=news aria-checked=false aria-label="Newsletter" tabindex=0 style="display:inline-block;width:30px;height:14px;background:#ccc"></span>
<fieldset><legend>Account type</legend><label><input type=radio name=kind value=p checked> Personal</label><label><input type=radio name=kind value=b> Business</label></fieldset>
<p><label for=lang>Language</label><select id=lang><option value="">Choose</option><option value=en>English</option><option value=de>German</option></select>
<p><span id=cl>Country</span><button type=button id=country aria-haspopup=listbox aria-expanded=false aria-labelledby="cl country">Select...</button>
<div id=stateslot></div>
<p><label for=city>City</label><div id=citybox style="border:1px solid;width:240px"><span id=cityv></span><input id=city role=combobox aria-autocomplete=list aria-expanded=false style="width:6px;border:0"></div>
<div><b>Colour</b><div id=colour tabindex=0 style="border:1px solid;width:100px;cursor:pointer">Pick one</div></div>
<p><label for=ref>Referral code</label><input id=ref required>
<p><label>Leave this empty <input name=website style="position:absolute;left:-9999px"></label>
<p><button>Create account</button></form>
<script>
const $=id=>document.getElementById(id);
// What a component framework does with an input it controls: it ignores an event when its own record of the
// value has not changed, and puts its state back into the element after every one.
function controlled(el,clean){
  const p=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value');let state='',seen='';
  Object.defineProperty(el,'value',{configurable:true,get(){return p.get.call(this)},set(v){seen=''+v;p.set.call(this,v)}});
  el._valueTracker={getValue:()=>seen};
  el.addEventListener('input',()=>{const now=p.get.call(el);if(now!==seen){seen=now;state=clean?clean(now):now;}
    setTimeout(()=>{if(p.get.call(el)!==state)p.set.call(el,state);seen=state;el.setAttribute('value',state);el.dataset.state=state;});});
}
controlled($('em'));controlled($('ph'),v=>{const d=v.replace(/\\D/g,'').slice(0,10);return d.length>6?'('+d.slice(0,3)+') '+d.slice(3,6)+'-'+d.slice(6):d;});
// A rich text editor that only believes trusted input.
$('ed').addEventListener('input',e=>{if(e.isTrusted)$('ed').dataset.model=$('ed').innerText;});
$('news').onclick=e=>{if(e.isTrusted)setTimeout(()=>$('news').setAttribute('aria-checked',$('news').getAttribute('aria-checked')!=='true'),60);};
function list(button,options,pick){
  button.addEventListener('click',()=>{
    if(button.getAttribute('aria-expanded')==='true'){button.setAttribute('aria-expanded','false');document.querySelectorAll('.pop').forEach(x=>x.remove());return;}
    button.setAttribute('aria-expanded','true');const pop=document.createElement('div');pop.className='pop';pop.setAttribute('role','listbox');
    const r=button.getBoundingClientRect();pop.style.left=r.left+'px';pop.style.top=(r.bottom+scrollY)+'px';
    for(const o of options){const d=document.createElement('div');d.className='row';d.setAttribute('role','option');d.textContent=o;
      d.addEventListener('mousedown',e=>{if(!e.isTrusted)return;button.textContent=o;button.setAttribute('aria-expanded','false');pop.remove();pick&&pick(o);});pop.append(d);}
    setTimeout(()=>{document.body.append(pop);requestAnimationFrame(()=>pop.classList.add('in'));},120);});
}
list($('country'),['Germany','United Kingdom','United States','United States Minor Outlying Islands'],o=>setTimeout(()=>{
  $('stateslot').innerHTML='<p><span id=sl>State</span><button type=button id=state aria-haspopup=listbox aria-expanded=false aria-labelledby="sl state">Select...</button>';
  list($('state'),['Ohio','Texas']);},500));
// An asynchronous search field: nothing is offered until something is typed, and leaving it clears what was typed.
let timer;$('city').addEventListener('input',()=>{clearTimeout(timer);document.querySelectorAll('.cpop').forEach(x=>x.remove());const q=$('city').value.toLowerCase();if(!q)return;
  timer=setTimeout(()=>{const pop=document.createElement('div');pop.className='pop in cpop';pop.id='cpop';pop.setAttribute('role','listbox');$('city').setAttribute('aria-controls','cpop');
    const r=$('citybox').getBoundingClientRect();pop.style.left=r.left+'px';pop.style.top=(r.bottom+scrollY)+'px';
    const all=['Berlin','Bern','London, Ontario','London, England'].filter(x=>x.toLowerCase().includes(q));
    for(const o of all){const d=document.createElement('div');d.setAttribute('role','option');d.textContent=o;d.onmousedown=e=>{e.preventDefault();$('cityv').textContent=o;$('city').value='';pop.remove();};pop.append(d);}
    if(!all.length)pop.textContent='No options';document.body.append(pop);},400);});
$('city').addEventListener('blur',()=>{$('city').value='';document.querySelectorAll('.cpop').forEach(x=>x.remove());});
// A dropdown that says nothing about being one.
$('colour').onclick=()=>{const open=document.getElementById('cm');if(open){open.remove();return;}const m=document.createElement('div');m.id='cm';m.style.cssText='border:1px solid;width:100px;background:#fff';
  for(const c of ['Dark red','Red','Blue']){const d=document.createElement('div');d.textContent=c;d.onclick=e=>{e.stopPropagation();$('colour').textContent=c;m.remove();};m.append(d);}$('colour').after(m);};
</script>"""

LISTS = """<!doctype html><title>Lists</title><style>.v{height:120px;width:200px;overflow:auto;border:1px solid;position:relative}</style>
<p><label for=free>Occupation</label><input id=free role=combobox aria-autocomplete=list aria-expanded=false>
<p><button type=button id=big aria-haspopup=listbox aria-expanded=false>Year</button>
<p><button type=button id=act aria-haspopup=menu>Actions</button>
<p><form onsubmit="event.preventDefault();document.title='SUBMITTED'"><button id=go>Pay now</button></form>
<p><button type=button id=tags aria-haspopup=listbox aria-expanded=false>Tags</button><span id=chosen></span>
<p><button type=button id=dis aria-haspopup=listbox disabled>Region</button>
<p><button type=button id=plain onclick="document.title='PRESSED'">Send <span id=words>now</span></button>
<p><button type=button id=checkout aria-haspopup=menu onclick="document.title='PAID'">Pay now</button>
<p><button type=button id=stuck aria-haspopup=listbox aria-expanded=false>Plan</button>
<div id=here></div><script>
const $=id=>document.getElementById(id),here=$('here');
$('big').onclick=()=>{if(here.firstChild){here.textContent='';return;}const box=document.createElement('div');box.className='v';box.setAttribute('role','listbox');const inner=document.createElement('div');inner.style.height=500*24+'px';box.append(inner);
  const draw=()=>{inner.textContent='';const from=Math.floor(box.scrollTop/24);for(let i=from;i<from+8&&i<500;i++){const d=document.createElement('div');d.setAttribute('role','option');d.style.cssText='position:absolute;height:24px;left:0;right:0;top:'+i*24+'px';d.textContent=1700+i;d.onclick=()=>{$('big').textContent=1700+i;here.textContent='';};inner.append(d);}};
  box.onscroll=draw;here.append(box);box.scrollTop=200*24;draw();};
$('act').onclick=()=>{if(here.firstChild){here.textContent='';return;}here.innerHTML='<div role=menu><div role=menuitem id=buy>Buy now</div><div role=menuitem>Rename</div></div>';$('buy').onclick=()=>document.title='BOUGHT';};
$('tags').onclick=()=>{const open=$('tags').getAttribute('aria-expanded')==='true';$('tags').setAttribute('aria-expanded',!open);if(open){here.textContent='';return;}here.innerHTML='<div role=listbox aria-multiselectable=true></div>';
  for(const t of ['Art','Music','Sport']){const d=document.createElement('div');d.setAttribute('role','option');d.setAttribute('aria-selected',$('chosen').textContent.includes(t));d.textContent=t;d.onclick=()=>{const on=d.getAttribute('aria-selected')!=='true';d.setAttribute('aria-selected',on);$('chosen').textContent=on?$('chosen').textContent+t+' ':$('chosen').textContent.replace(t+' ','');};here.firstChild.append(d);}};
$('stuck').onclick=()=>{here.innerHTML='<div role=listbox><div role=option>Basic</div></div>';here.firstChild.firstChild.onclick=()=>{here.textContent='';};};
</script>"""

# A field that empties another, one drawn again on every change, and one that never takes anything.
TROUBLE = """<!doctype html><title>Trouble</title><form><label>One <input id=a></label><label>Two <input id=b></label>
<div id=slot></div><label>Stubborn <input id=s></label><label>Same <input id=d1></label><label>Same <input id=d2></label>
<label>Quantity <input id=q type=number></label><label>Locked <input id=l disabled></label><label>Photo <input type=file id=ph></label></form><script>
let once=false;document.getElementById('b').addEventListener('input',()=>{if(!once){once=true;setTimeout(()=>{document.getElementById('a').value='';},50);}});
const draw=v=>{const slot=document.getElementById('slot');slot.innerHTML='<label>Nickname <input id=n></label>';const n=document.getElementById('n');n.value=v;n.onchange=()=>draw(n.value);};draw('');
document.getElementById('s').addEventListener('input',e=>{e.target.value='';});
</script>"""

ALERTS = """<!doctype html><title>Alerts</title><label>One <input id=a onchange="alert('Bad value')"></label><label>Two <input id=b></label>"""

FRAMED = """<!doctype html><title>Framed</title><label>Outer <input id=o></label><iframe srcdoc="<label>Card holder <input id=c></label>" style="margin-top:80px"></iframe>
<div id=host></div><script>const r=document.getElementById('host').attachShadow({mode:'open'});r.innerHTML='<label for=s>Shadow name</label><input id=s>';</script>"""

BLANK = "<!doctype html><title>Nothing</title><body><div id=root></div>"

# Loads nothing for 0.7 s after the click, then asks the server and draws the answer.
LATE = """<!doctype html><title>Late</title><button id=go>Load</button><div id=clock></div><div id=out></div><script>
setInterval(()=>{document.getElementById('clock').textContent=new Date().getMilliseconds();},90);
document.getElementById('go').onclick=()=>{fetch('/slow?ms=1800').then(r=>r.text()).then(t=>{document.getElementById('out').textContent='Loaded '+t;});};
</script>"""

RESTLESS = """<!doctype html><title>Restless</title><div id=out></div><script>
let n=0;setInterval(()=>{const p=document.createElement('p');p.textContent='A line of text that keeps arriving, number '+(n++);document.getElementById('out').append(p);},100);
if(location.search==='?hang')fetch('/slow?ms=20000');</script>"""

POLLING = """<!doctype html><title>Polling</title><p>Ready</p><script>
const poll=()=>fetch('/slow?ms=30&t='+Date.now()).then(()=>setTimeout(poll,200));poll();</script>"""

DRAFT = """<!doctype html><title>Draft</title><form><label>Message <textarea id=m></textarea></label><label>File <input type=file id=f></label>
<input type=search id=q><button>Send</button></form>"""

GUARDED = """<!doctype html><title>Guarded</title><div id=pad style="height:50px">Canvas editor</div><script>
addEventListener('beforeunload',e=>{e.preventDefault();e.returnValue='';});</script>"""

DOWNLOADS = """<!doctype html><title>Files</title><a id=one href=/file/report.csv?attach=1>Export</a> <a id=slow href="/trickle.bin?hold=1">Big file</a>
<a id=none href=#>Nothing</a> <button id=blob>Make file</button><script>
document.getElementById('blob').onclick=()=>{const a=document.createElement('a');a.href=URL.createObjectURL(new Blob(['hello']));a.download='made here.txt';a.click();};</script>"""

# Fields whose content must never come back, though the page does not type them as passwords.
PRIVATE = r"""<!doctype html><title>Private</title><label>Verification code <input id=vc></label>
<label>Choose it <input id=shown name=newPassword></label><label>Card number <input id=card></label>
<label>Access token <input id=token></label><label>Postcode <input id=post></label><script>
card.addEventListener('input',()=>{card.value=card.value.replace(/\D/g,'').replace(/(.{4})(?=.)/g,'$1 ');});
token.addEventListener('input',()=>{token.value=token.value.toUpperCase();});</script>"""

# A label that also names its field by aria-label, so the words belong to both elements.
LABELLED = """<!doctype html><title>Labelled</title><label>Name <input id=name aria-label=Name></label>
<label id=lt for=town>Town</label><input id=town aria-label=Town><label>Plan <select id=plan aria-label=Plan><option>Free<option>Paid</select></label>
<label>Terms <input type=checkbox id=terms aria-label=Terms></label><script>town.onkeydown=e=>{town.dataset.key=e.key}</script>"""

WORDS = """<!doctype html><title>Words</title><style>nav{display:none}</style><nav><a href=#menu onclick="hit='hidden menu'">Sign in</a></nav>
<div class=page><h1>Welcome</h1><p>Read this before you <b>start</b>.</p><div class=bar><a href=#in onclick="hit='link'">Sign in</a>
<button onclick="hit='save'"><span>Save</span><kbd>Ctrl S</kbd></button><div onclick="hit='card'"><div><span>Open card</span></div></div>
<ul role=listbox><li role=option onclick="hit='second'">Second <i>row</i></li></ul></div><div id=host></div><p>Plain words</p>
<div style="height:500px" onclick="hit='middle of the page'"></div></div><script>var hit='';
host.attachShadow({mode:'open'}).innerHTML='<section><button><em>Inside</em></button></section>';
host.shadowRoot.querySelector('button').onclick=()=>hit='inside'</script>"""
ALL = {
    "/signup": SIGNUP, "/lists": LISTS, "/trouble": TROUBLE, "/alerts": ALERTS, "/framed": FRAMED, "/blank": BLANK,
    "/late": LATE, "/restless": RESTLESS, "/polling": POLLING, "/draft": DRAFT, "/guarded": GUARDED, "/private": PRIVATE, "/labelled": LABELLED, "/words": WORDS, "/downloads": DOWNLOADS,
}
