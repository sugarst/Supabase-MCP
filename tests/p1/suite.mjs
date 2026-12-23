import assert from 'node:assert/strict';
function linked(ctx,index,scope){
    const access=ctx.login(['employee-a','employee-b'][index],scope);
    ctx.client(`const r=await fetch('https://api/pilot/link',{method:'POST',headers:{authorization:'Bearer '+process.env.TOKEN,
        'content-type':'application/json'},body:JSON.stringify({email:process.env.EMAIL,password:process.env.PASSWORD})});
        if(r.status!==204)throw Error('link '+r.status);`,{NODE_EXTRA_CA_CERTS:'/tmp/ca',TOKEN:access,
        EMAIL:ctx.actors[index].email,PASSWORD:ctx.password});
    return access;
}

export async function production(ctx){
    const {file,client,sql,writer,grant}=ctx;
    const {docker,exec,ready,request,name}=ctx;
    const control=(action,alias)=>docker([action,...(action==='stop'?['-t','1']:[]),name(alias)]);
    const read=mode=>client(file('tests/p1/load.mjs'),{NODE_EXTRA_CA_CERTS:'/tmp/ca',TOKEN:ctx.actors[0].access,
        DATA:writer.data,ORDER:writer.order,MODE:mode,ROUNDS:'12'});
    client(`const r=await fetch('https://api:4443/mcp');if(r.status!==400)throw Error('missing certificate '+r.status)`,
        {NODE_EXTRA_CA_CERTS:'/tmp/ca'});
    exec('broker.test',['node','--input-type=module'],`import {request} from 'node:https';
        import {readFileSync as read} from 'node:fs';
        request('https://api:4443/mcp',{cert:read('/identity/tls.crt'),key:read('/identity/tls.key')},r=>{
            if(r.statusCode!==403)throw Error('wrong workload accepted');
        }).end();`);
    if(process.env.MCP_MRTR==='1'){
        const token=linked(ctx,0,'generic.write order.check');
        const reader=linked(ctx,1,'generic.write order.check');
        const op=(mode,state)=>client(file('tests/p1/write.mjs'),{NODE_EXTRA_CA_CERTS:'/tmp/ca',TOKEN:token,
            READER:reader,MODE:mode,STATE:state??''});
        const count=()=>sql('select count(*) from orders;');
        const before=count();
        const pending=op('prepare');
        assert.equal(count(),before);
        sql("delete from mcp_private.tool_roles where subject='"+writer.sub+"';");
        op('revoked',pending);
        assert.equal(count(),before);
        sql(grant.replace("'writer'","'admin'"));
        try{console.log(op('write'));}
        finally{sql("delete from mcp_private.tool_roles where subject='"+writer.sub+"' and role_name='admin';"+grant);}
        assert.equal(count(),before);
        assert.equal(sql("select count(*) from mcp_private.audit_events a join mcp_private.audit_events b using(call_id,service,confirmation_ref) "+
            "where a.phase='intent' and b.outcome='ok' and a.tool in ('insert_orders','update_orders','delete_orders');"),'3');
    }
    const trace=sql("select a.trace_id from mcp_private.audit_events a join mcp_private.audit_events b using(trace_id) "+
        "where a.service='order' and b.tool='get_orders' order by a.received_at limit 1;");
    await ready(()=>{
        const logs=docker(['logs',name('otel')]);
        assert(logs.split(trace).length>=3 && logs.includes('get_orders') && logs.includes('check_order'),'missing paired spans');
        for(const value of [writer.sub,writer.order,ctx.password,ctx.workload,ctx.exchange,'eyJ'])assert(!logs.includes(value));
    });
    const series=()=>JSON.parse(request('http://metrics:8428/api/v1/query?query='+encodeURIComponent(
        '{__name__=~"mcp_tool_duration.*count"}'))).data.result;
    await ready(()=>assert(series().some(row=>row.metric.tool==='check_order'),'missing VM series'));
    console.log('PASS client certificates, wrong workload denied, OTLP paired trace + scrub, vmagent metrics');
    const up=()=>JSON.parse(request('http://metrics:8428/api/v1/query?query='+encodeURIComponent(
        'up{job="mcp"}'))).data.result[0]?.value[1];
    // vmagent scrapes every 2s and VictoriaMetrics may serve a cached sample.
    // A stopped collector is intentional here, so do not use the startup watchdog.
    async function waitScrape(expected){
        for(let i=0;i<30;i++){
            if(up()===expected)return;
            await new Promise(resolve=>setTimeout(resolve,1100));
        }
        throw Error('collector scrape did not transition to '+expected);
    }
    control('stop','otel');
    read('probe');
    await waitScrape('0');
    control('start','otel');
    await ready(()=>request('http://otel:8889/metrics'));
    await waitScrape('1');
    read('recover');
    await ready(()=>assert(docker(['logs','--since','15s',name('otel')]).includes('check_order')));
    console.log('PASS telemetry outage and resumed export');
    ctx.actors[0].access=linked(ctx,0,'order.check');
    const results=JSON.parse(read('load'));
    console.log('LOAD',JSON.stringify(results));
    const slow=results.filter(x=>x.path==='gateway' && x.p95-results.find(d=>d.path==='direct' && d.c===x.c).p95>300 ||
        x.path==='order' && x.p95>2000);
    console.log('Performance advisories',JSON.stringify(slow));
    control('stop','order.test');
    try{read('down');}finally{control('start','order.test');}
    await ready(()=>request('http://order.test:8080/healthz'));
    read('recover');
    console.log('PASS order outage isolated and recovered');
}
