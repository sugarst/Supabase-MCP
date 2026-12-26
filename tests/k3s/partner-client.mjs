// Loaded into the disposable PKCE client. Tokens stay in this process.
async function execute() {
    const active=input.fault==='active';
    const names=['partner__order_seen','partner__stock_seen'];
    const params=[{orderId:own},{itemId:input.stock}];
    const owner={token:(await login(desktop,'employee-a','order.check inventory.read partner.check')).access_token};
    await start(owner,userA);
    const tools=await list(owner);
    requireOk(names.every(name=>tools.includes(name)===active),'visibility');
    requireOk((await tool(owner,'generic__get_orders',{id:own})).id===own,'order-read');
    requireOk((await tool(owner,'generic__get_stock_items',{id:input.stock})).available===2,'stock-read');
    const events=[await order(owner)];
    const deniedCall=async (user,name,args)=>{
        const status=(await rawCall(user,name,args)).status;
        requireOk(status===403,'deny-'+name.replaceAll('_','-')+'-'+status);
    };
    let blocked=0;
    if (active) {
        const p=await preview(owner);
        requireOk(p.releaseDigest===input.policy && p.tools.length===13,'preview-'+p.tools.length);
        await success(await api(owner,'authorization',undefined,'DELETE'),204,'reset-lab-consent');
        await consent(owner,13);
        for (const i of [0,1]) {
            const name=names[i];
            const allowed=p.tools.filter(t=>t.name===name);
            requireOk(allowed.length===1,'selection');
            const pat=await success(await api(owner,'tokens',{name:'visibility-'+i,tools:allowed,
                releaseDigest:p.releaseDigest,ttlDays:7},'POST',randomUUID()),201,'mint');
            requireOk((await open(pat)).join()===name,'pat-list');
            const result=await tool(pat,name,params[i]);
            requireOk(result.result===['order_visible','stock_visible'][i] &&
                Object.keys(result).sort().join()==='result,traceId','visible-'+i);
            events.push(result.traceId);
            await deniedCall(pat,names[1-i],params[1-i]);
            const wrong=await rawCall(pat,name,params[1-i]);
            requireOk(wrong.status===400,'wrong-argument-'+wrong.status);
            const mixed=await rawCall(pat,name,{...params[0],...params[1]});
            if (mixed.status!==400) {
                requireOk(mixed.status===200,'mixed-http-'+mixed.status);
                const raw=await mixed.text();
                const rpc=JSON.parse(raw.startsWith('{')?raw:raw.split('\n').find(l=>l.startsWith('data:')).slice(5));
                requireOk(!rpc.result && rpc.error?.code===-32602,'mixed-params-'+(rpc.error?.code??0));
            }
            await deniedCall(pat,'generic__get_orders',{id:own});
            await deniedCall(pat,'generic__get_stock_items',{id:input.stock});
            blocked+=5;
        }
        await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke');
    } else {
        for (const i of [0,1]) await deniedCall(owner,names[i],params[i]);
        blocked=2;
    }
    await step('verified',events);
    return {active,blocked,tools};
}

function validateM2(m) {
    requireOk(m.blocked===(m.active?10:2),'negative-controls');
    return 'verified';
}
