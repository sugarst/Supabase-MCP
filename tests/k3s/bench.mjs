// Loaded with the lab's client helpers via stdin, never log bearer tokens or payloads.
const direct=input.mode==='direct';
const order=input.mode==='order';
const active=[];
const report=[];
const measured=async u=>{
    const start=performance.now();
    if(order) {
        const args={orderId:u.order,expectedStatus:'paid'};
        assert.equal((await tool(u,'order__check_order',args)).result,'match');
    } else {
        const rows=await tool(u,direct?'list_orders':'generic__list_orders',{});
        assert(rows.length===1 && rows[0].id===u.order,'RLS mismatch');
    }
    return performance.now()-start;
};
try {
    for(const u of input.users.filter(u=>!order||u.pilot)){
        if(!direct) assert.equal((await send(u,'/link',{email:u.email,password:input.password})).status,204);
        active.push(u);
        await rpc(u,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'bench',version:'1'}});
        await rpc(u,'tools/list');
    }
    const first=Math.ceil(await measured(active[0]));
    for (const c of input.steps){
        const run=i=>measured(active[i%active.length]);
        await Promise.all(Array.from({length:c},(_,i)=>run(i)));
        const times=[];
        await Promise.all(Array.from({length:c},async(_,i)=>{
            for(let j=0;j<input.rounds;j++) times.push(await run(i+j));
        }));
        times.sort((a,b)=>a-b);
        const p=q=>Math.ceil(times[Math.ceil(times.length*q)-1]);
        report.push({c,n:times.length,p50:p(.5),p95:p(.95),p99:p(.99)});
    }
    console.log(JSON.stringify({mode:input.mode,first,report}));
}finally{
    if(!direct)for(const u of active)await send(u,'/link',null,'DELETE');
}
