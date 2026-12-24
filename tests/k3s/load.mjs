const list=[];
try {
    for (const u of input.users) {
        assert.equal((await send(u,'/link',{email:u.email,password:input.password})).status,204);
        await rpc(u,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'verify-load',version:'1'}});
        await rpc(u,'tools/list');
        list.push(u);
    }
    for (const concurrency of [1,4,8,16]) {
        const durations=[];
        const tasks=Array.from({length:concurrency},async(_,i)=>{
            for(let j=0;j<3;j++) {
                const u=list[(i+j)%2];
                const start=performance.now();
                const rows=await tool(u,'generic__list_orders',{});
                assert(rows.length===1 && rows[0].id===u.order,'cross-user result');
                durations.push(Math.round(performance.now()-start));
            }
        });
        const result=await Promise.allSettled(tasks);
        durations.sort((a,b)=>a-b);
        console.log('read concurrency',concurrency,'success',durations.length,'p95 ms',
            durations[Math.ceil(durations.length*0.95)-1],'failed workers',result.filter(x=>x.status==='rejected').length);
        assert.equal(durations.length,concurrency*3);
    }
} finally {
    for(const u of list) await send(u,'/link',null,'DELETE');
}
