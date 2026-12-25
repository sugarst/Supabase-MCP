// Joined to the trusted M2 client by governed.client. The contract is stdin data only.
async function execute() {
    const {stage,contract:c,baseline}=input.probe;
    const owner={token:(await login(desktop,'employee-a','order.check inventory.read '+c.scope)).access_token};
    await start(owner,userA);
    const tools=await list(owner);
    const names=c.tools.map(t=>c.service+'__'+t.name);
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
    async function control(phase) {
        const start=Date.now();
        requireOk((await tool(owner,'generic__get_stock_items',{id:input.stock})).available===2,'generic');
        events.push({kind:'control',trace:await order(owner)});
        samples.push({phase,start,elapsed:Date.now()-start});
    }
    async function check(who,i,expected,missing=false) {
        const r=await tool(who,names[i],args(i,missing));
        requireOk(r.result===expected && Object.keys(r).sort().join()==='result,traceId','result-'+i);
        events.push({kind:names[i],trace:r.traceId});
        results.push(r.result);
    }
    if (!active) {
        await control(stage);
        for (const [i,name] of names.entries()) await deny(owner,name,args(i));
        await step('checked',events);
        return {stage,tools,blocked,events,samples};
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
    if (stage==='roll') {
        const pat=await mint(0);
        for (const phase of ['promote','rollback','verified']) {
            requireOk(same(await list(owner),tools) && same(await list(pat),names),'list-drift');
            requireOk((await preview(owner)).releaseDigest===p.releaseDigest,'policy-drift');
            await control(phase);
            await check(pat,0,phase==='rollback'?c.rule.expected:c.tools[0].expected);
            await deny(pat,'generic__'+c.tools[0].target,{id:args(0)[c.tools[0].from]});
            await step(phase,events);
            if (phase==='verified') break;
            const wait=step('apply-'+phase);
            try {
                await delay(1800);
                await control('during-'+phase);
            } finally { await wait; }
            await delay(62000);
        }
        await closeGrant(owner,pat);
        return {stage,events,results,samples,blocked,revoked:401};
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
    owner.token=(await login(desktop,'employee-a','order.check inventory.read '+c.scope)).access_token;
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
