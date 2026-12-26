// Joined to the trusted M2 client by governed.client. The contract is stdin data only.
async function execute() {
    const {stage,contract:c,baseline}=input.probe;
    const scope=c.version===2?c.tools.map(t=>t.unit+'.check').join(' '):c.scope;
    const owner={token:(await login(desktop,'employee-a','order.check inventory.read '+scope)).access_token};
    await start(owner,userA);
    const tools=await list(owner);
    const names=c.tools.map(t=>(t.unit??c.service)+'__'+t.name);
    const active=!['before','after'].includes(stage);
    const same=(a,b)=>JSON.stringify(a)===JSON.stringify(b);
    if (baseline) requireOk(same(tools,[...baseline,...(active?names:[])].sort()),'control-list');
    requireOk(names.every(n=>tools.includes(n)===active),'visibility');
    const p=await preview(owner);
    requireOk(p.releaseDigest===input.policy && same(p.tools.map(t=>t.name).sort(),tools),'preview');
    const events=[],samples=[],results=[];
    let blocked=0;
    function args(i,missing=false) {
        const t=c.tools[i];
        const id=t.target==='get_orders'?own:input.stock;
        return {...t.arguments,[t.from]:missing?randomUUID():id};
    }
    async function deny(who,name,parameters) {
        const response=await rawCall(who,name,parameters);
        requireOk(response.status===403,'denied-'+response.status);
        blocked++;
    }
    async function control(phase,peers=[]) {
        const start=Date.now();
        requireOk((await tool(owner,'generic__get_stock_items',{id:input.stock})).available===2,'generic');
        events.push({kind:'control',trace:await order(owner)});
        for (const [pat,i] of peers) await check(pat,i,c.tools[i].expected);
        samples.push({phase,start,elapsed:Date.now()-start});
    }
    async function check(who,i,expected,missing=false) {
        const r=await tool(who,names[i],args(i,missing));
        requireOk(r.result===expected && Object.keys(r).sort().join()==='result,traceId','result-'+i);
        events.push({kind:names[i],trace:r.traceId});
        results.push(r.result);
    }
    if (stage==='refresh') {
        requireOk(new Set(input.pods).size===2,'distinct-replicas');
        await step('arm');
        const first=replica;
        events.push({kind:'control',trace:await order(owner)});
        await step('crossed',events);
        requireOk(replica===first+1,'first-request');
        events.push({kind:'control',trace:await order(owner)});
        requireOk(replica===first+2,'second-request');
        await step('renewed',events);
        const hidden=[otherTenant,noTenant,foreign];
        for (const id of hidden) {
            requireOk(await tool(owner,'generic__get_orders',{id})===null,'direct-isolation');
            const r=await tool(owner,checkName,{orderId:id,expectedAmount:'10.00'});
            requireOk(r.result==='not_found_or_not_visible','nested-isolation');
            events.push({kind:'control',trace:r.traceId});
        }
        await deny(owner,'generic__export_stock_items_csv',{});
        const logout=(await send(owner,'/session',undefined,'DELETE')).status;
        requireOk(logout===204,'logout-'+logout);
        await deny(owner,checkName,{orderId:own,expectedAmount:'10.00'});
        await step('logged-out',events);
        return {stage,events,blocked,logout,hiddenPairs:hidden.length};
    }
    if (!active) {
        await control(stage);
        for (const [i,name] of names.entries()) await deny(owner,name,args(i));
        await step('checked',events);
        return {stage,tools,blocked,events,samples};
    }
    if (stage==='concurrent') {
        requireOk(input.pods.length===2 && new Set(input.pods).size===2,'distinct-replicas');
        async function overlap(label,a,b) {
            await step(label+'-arm',events);
            const first=replica;
            const traces=await Promise.all([order({...a}),delay(2100).then(()=>order({...b}))]);
            requireOk(replica===first+2,'two-requests');
            for (const trace of traces) events.push({kind:'control',trace});
            await step(label+'-done',events);
        }
        async function revoke(label,user,action) {
            await step(label+'-arm',events);
            const first=replica;
            const [pending,removed]=await Promise.all([
                rawCall(user,checkName,{orderId:own,expectedAmount:'10.00'}),delay(600).then(action)]);
            requireOk(replica===first+2 && removed.status===204,'peer-revocation');
            requireOk(pending.status===403,'pending-'+pending.status);
            await step(label+'-done',events);
            return pending.status;
        }
        await overlap('oauth',owner,owner);
        await success(await api(owner,'authorization',undefined,'DELETE'),204,'reset-lab-consent');
        await consent(owner,tools.length);
        async function scoped(name) {
            const pat=await success(await api(owner,'tokens',{name,tools:p.tools.filter(t=>t.name===checkName),
                releaseDigest:p.releaseDigest,ttlDays:7},'POST',randomUUID()),201,'mint');
            requireOk(same(await open(pat),[checkName]),'pat-selection');
            return pat;
        }
        const a=await scoped('alpha'), b=await scoped('beta');
        requireOk(a.id!==b.id && a.session!==b.session,'independent-tokens');
        await overlap('keycloak',a,a);
        await overlap('supabase',a,b);
        await denied(a);
        await denied(b);
        const revoked=await revoke('revoke',a,()=>api(owner,'authorization',undefined,'DELETE'));
        for (const pat of [a,b]) requireOk((await rawCall(pat)).status===401,'revoked-pat');
        const logout=await revoke('logout',owner,()=>send(owner,'/session',undefined,'DELETE'));
        await deny(owner,checkName,{orderId:own,expectedAmount:'10.00'});
        await step('clean',events);
        return {stage,events,revoked,logout,scopeDenials:8,retiredTokens:2,blocked};
    }
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'reset-lab-consent');
    await consent(owner,tools.length);
    const issueOne=i=>api(owner,'tokens',{name:'probe-'+i,tools:p.tools.filter(t=>t.name===names[i]),
        releaseDigest:p.releaseDigest,ttlDays:7},'POST',randomUUID());
    async function mint(i) {
        const pat=await success(await issueOne(i),201,'mint');
        requireOk(same(await open(pat),[names[i]]),'pat-selection');
        return pat;
    }
    if (stage==='active') {
        await control(stage);
        for (const [i,name] of names.entries()) {
            const pat=await mint(i);
            await check(pat,i,c.tools[i].expected);
            await check(pat,i,c.tools[i].missing,true);
            for (const [j,other] of names.entries()) if (i!==j) await deny(pat,other,args(j));
            await denied(pat);
            blocked+=4;
            await deny(pat,checkName,{orderId:own,expectedAmount:'10.00'});
            const wrong=await rawCall(pat,name,c.tools[i].arguments);
            requireOk(wrong.status===400,'missing-uuid-'+wrong.status);
            blocked++;
            const mixed=await rawCall(pat,name,{...args(i),unregisteredField:1});
            if (mixed.status!==400) {
                requireOk(mixed.status===200,'extra-field-http');
                const raw=await mixed.text();
                const msg=JSON.parse(raw.startsWith('{')?raw:raw.split('\n').find(l=>l.startsWith('data:')).slice(5));
                requireOk(!msg.result && msg.error?.code===-32602,'extra-field');
            }
            blocked++;
        }
        await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke');
        await step('checked',events);
        return {stage,tools,blocked,events,samples,results};
    }
    if (stage==='fault') {
        const i=names.indexOf(c.rule.tool), j=1-i;
        requireOk(names.length===2 && i>=0 && c.version===2,'fault-selection');
        const target=await mint(i), peer=await mint(j);
        await check(target,i,c.tools[i].expected);
        const latency={generic:[],order:[],peer:[]}, failures=[];
        const recovery=step('replace',events);
        try {
            await delay(1800);
            await control('during-replace',[[peer,j]]);
        } finally { await recovery; }
        await check(target,i,c.tools[i].expected);
        await step('stop',events);
        for (let wave=0;wave<4;wave++) {
            if (wave) await delay(62000);
            const res=await rawCall(target,names[i],args(i));
            if (res.status===200) {
                const raw=await res.text();
                const rpc=JSON.parse(raw.startsWith('{')?raw:raw.split('\n').find(l=>l.startsWith('data:')).slice(5));
                requireOk(rpc.error || rpc.result?.isError===true,'false-success');
            } else {
                // Envoy may return HTTP 500 when this backend has no endpoints. The controller
                // independently requires zero Pods and no successful tool audit in this window.
                requireOk([500,502,503,504].includes(res.status),'unexpected-outage-'+res.status);
            }
            failures.push(res.status);
            await deny(peer,names[i],args(i));
            await deny(target,names[j],args(j));
            for (let n=0;n<5;n++) {
                let start=Date.now();
                requireOk((await tool(owner,'generic__get_stock_items',{id:input.stock})).available===2,'generic');
                latency.generic.push(Date.now()-start);
                start=Date.now();
                events.push({kind:'control',trace:await order(owner)});
                latency.order.push(Date.now()-start);
                start=Date.now();
                await check(peer,j,c.tools[j].expected);
                latency.peer.push(Date.now()-start);
            }
        }
        await step('resume',events);
        await check(target,i,c.tools[i].expected);
        await check(peer,j,c.tools[j].expected);
        await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke');
        await step('recovered',events);
        return {stage,events,results,blocked,samples,latency,failures};
    }
    if (stage==='roll') {
        const target=c.rule.tool??names[0];
        const pats=[],permissions=[];
        for (const i of names.keys()) pats.push(await mint(i));
        const peers=pats.map((pat,i)=>[pat,i]).filter(([,i])=>names[i]!==target);
        for (const phase of ['promote','rollback','verified']) {
            requireOk(same(await list(owner),tools),'list-drift');
            requireOk((await preview(owner)).releaseDigest===p.releaseDigest,'policy-drift');
            await control(phase);
            for (const [i,pat] of pats.entries()) {
                const visible=await list(pat);
                requireOk(same(visible,[names[i]]),'pat-drift');
                const expected=phase==='rollback' && names[i]===target?c.rule.expected:c.tools[i].expected;
                await check(pat,i,expected);
                await check(pat,i,c.tools[i].missing,true);
                const deniedNames=['generic__'+c.tools[i].target];
                await deny(pat,deniedNames[0],{id:args(i)[c.tools[i].from]});
                for (const [j,other] of names.entries()) if (i!==j) {
                    await deny(pat,other,args(j));
                    deniedNames.push(other);
                }
                permissions.push({phase,visible,denied:deniedNames});
            }
            await step(phase,events);
            if (phase==='verified') break;
            const wait=step('apply-'+phase);
            try {
                await delay(1800);
                await control('during-'+phase,peers);
            } finally { await wait; }
            await delay(62000);
        }
        await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke');
        const revoked=[];
        for (const [i,pat] of pats.entries()) {
            const status=(await rawCall(pat,names[i],args(i))).status;
            requireOk(status===401,'revocation');
            revoked.push(status);
        }
        return {stage,events,results,samples,blocked,revoked,permissions};
    }
    requireOk(stage==='withdraw','stage');
    const pats=[];
    for (const [i,t] of c.tools.entries()) {
        pats.push(await mint(i));
        await check(pats[i],i,t.expected);
    }
    const next=await step('retire',events);
    input.pods=next.pods;
    const old=[];
    for (const [i,name] of names.entries()) {
        const status=(await rawCall(pats[i],name,args(i))).status;
        requireOk([401,403].includes(status),'old-'+status);
        old.push(status);
    }
    owner.token=(await login(desktop,'employee-a','order.check inventory.read '+scope)).access_token;
    delete owner.session;
    await start(owner,userA);
    const latest=await preview(owner);
    requireOk(latest.releaseDigest===next.active && same(latest.tools.map(t=>t.name).sort(),baseline),'retired');
    const stale=(await issueOne(0)).status;
    requireOk(stale===409,'stale-'+stale);
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'cleanup');
    return {stage,old,stale,events};
}
function validateM2(m) {
    requireOk(m.stage===input.probe.stage && m.events.length>0,'metrics');
    return 'verified';
}
