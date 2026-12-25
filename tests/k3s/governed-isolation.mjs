async function execute() {
    const owner={token:(await login(desktop,'employee-a','order.check inventory.check inventory.read')).access_token};
    await start(owner,userA);
    const orders=input.fault==='order';
    const target=orders ? {name:checkName,arguments:{orderId:own,expectedAmount:'10.00'}} : {name:inventory,arguments:body};
    const control=orders ? stock : order;
    const idValue=orders ? input.stock : own;
    const read=async()=>requireOk((await tool(owner,orders?'generic__get_stock_items':'generic__get_orders',
        {id:idValue})).id===idValue,'direct-read');
    await read();

    async function blocked(cancel) {
        const start=Date.now();
        const signal=AbortSignal.timeout(cancel?2500:16000);
        let response;
        try {
            response=await send(owner,'/mcp',{jsonrpc:'2.0',id:++id,method:'tools/call',
                params:target},'POST',headers(owner),signal);
        } catch (e) {
            requireOk(cancel && signal.aborted && e.name==='AbortError','unexpected-transport');
            return {outcome:'aborted',ms:Date.now()-start};
        }
        requireOk(!cancel,'cancel-not-observed');
        if (response.status===200) {
            const raw=await response.text();
            const rpc=JSON.parse(raw.startsWith('{')?raw:raw.split('\n').find(l=>l.startsWith('data:')).slice(5));
            requireOk(rpc.error || rpc.result?.isError===true,'false-success');
        } else requireOk([502,503,504].includes(response.status),'unexpected-'+response.status);
        return {outcome:'error-'+response.status,ms:Date.now()-start};
    }
    const controls=async()=>{
        const proof=[];
        for (let i=0;i<10;i++) {
            const start=Date.now();
            await read();
            const mid=Date.now();
            proof.push(await control(owner));
            samples.push(mid-start);
            checks.push(Date.now()-mid);
        }
        return proof;
    };
    const samples=[],checks=[],burst=[];
    for (let wave=0;wave<2;wave++) {
        if (wave) await delay(62000);
        await step('lock',[await order(owner),await stock(owner)]);
        const batch=async()=>{
            // Let the burst reach the limiter before cancellation frees a slot.
            const first=blocked(wave===0);
            await delay(280);
            return Promise.all([first,...Array.from({length:7},()=>blocked(false))]);
        };
        const [results,proof]=await Promise.all([batch(),controls()]);
        burst.push(...results);
        await step('unlock',proof);
    }
    await step('restored',[await order(owner),await stock(owner)]);
    const p95=xs=>[...xs].sort((a,b)=>a-b)[Math.ceil(xs.length*0.95)-1];
    return {burst,samples,checks,readP95:p95(samples),controlP95:p95(checks)};
}
function validateM2(m) {
    requireOk(m.samples.length===20 && m.checks.length===20 && m.burst.length===16,'isolation');
    requireOk(m.burst.filter(r=>r.outcome==='aborted').length===1 && m.burst[8].ms>=4000,'fault-window');
    requireOk(m.readP95<=500 && m.controlP95<=2000,'latency-'+m.readP95+'-'+m.controlP95);
    return 'verified';
}
