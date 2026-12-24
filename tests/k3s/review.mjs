// Synthetic, lab-only second workload. The caller can learn one boolean, never the full row.
import {createServer,request} from 'node:https';
import {readFileSync} from 'node:fs';
import {createHash,createPublicKey,verify} from 'node:crypto';
import assert from 'node:assert/strict';

const tls={key:readFileSync('/tls/tls.key'),cert:readFileSync('/tls/tls.crt'),ca:readFileSync('/tls/ca.crt')};
const issuer='https://api/realms/mcp';
const keys=(await (await fetch(issuer+'/protocol/openid-connect/certs')).json()).keys;
function receipt(bearer){
    assert(bearer?.startsWith('Bearer '));
    const [header,payload,sig,...extra]=bearer.slice(7).split('.');
    assert(extra.length===0);
    const decode=x=>JSON.parse(Buffer.from(x,'base64url'));
    const {kid,alg}=decode(header);
    assert(alg==='RS256');
    const key=createPublicKey({format:'jwk',key:keys.find(k=>k.kid===kid && k.use==='sig')});
    assert(verify('sha256',Buffer.from(header+'.'+payload),key,Buffer.from(sig,'base64url')));
    const c=decode(payload);
    assert(c.iss===issuer && c.azp==='exchange' && c.sub && c.jti && c.exp>Date.now()/1000);
    assert([c.aud].flat().join(',')==='review-mcp' && c.scope.split(' ').includes('review.read'));
    return {ref:createHash('sha256').update(c.jti).digest('hex'),sub:c.sub};
}
async function lookup({ref,sub},id){
    return new Promise((resolve,reject)=>{
        const op=request('https://delegation:8080/mcp',{...tls,method:'POST',headers:{
            accept:'application/json, text/event-stream','content-type':'application/json',
            'mcp-protocol-version':'2025-11-25','x-review-subject':sub,'x-review-grant':ref,
            'x-review-workload':process.env.WORKLOAD}},async r=>{
                try {
                    assert.equal(r.statusCode,200);
                    let raw='';
                    for await(const part of r)raw+=part;
                    const res=JSON.parse(raw.split('\n').find(l=>l.startsWith('data:'))?.slice(5)??raw);
                    assert(res.result&&!res.result.isError);
                    const row=JSON.parse(res.result.content[0].text);
                    resolve(row?.id===id);
                } catch(e){reject(e);}
            });
        op.on('error',reject);
        op.setTimeout(8000,()=>op.destroy());
        op.end(JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/call',params:{name:'get_orders',arguments:{id}}}));
    });
}
createServer({...tls,requestCert:true,rejectUnauthorized:true},async(req,res)=>{
    try{
        assert(req.socket.getPeerCertificate().subject.CN==='gateway');
        assert(req.url==='/mcp'&&req.method==='POST');
        const delegation=receipt(req.headers.authorization);
        let raw='';
        for await(const part of req){raw+=part;assert(raw.length<65536);}
        const {method,id,params}=JSON.parse(raw);
        let result;
        if(method==='initialize')result={protocolVersion:'2025-11-25',capabilities:{tools:{}},serverInfo:{name:'review',version:'1'}};
        else if(method==='notifications/initialized')return res.writeHead(202).end();
        else if(method==='tools/list')result={tools:[{name:'visible',description:'Visibility check',
            inputSchema:{type:'object',properties:{item:{type:'string'}},required:['item'],additionalProperties:false}}]};
        else {
            assert(method==='tools/call'&&params.name==='visible');
            const visible=await lookup(delegation,params.arguments.item);
            result={content:[{type:'text',text:JSON.stringify({visible})}]};
        }
        res.writeHead(200,{'content-type':'application/json'}).end(JSON.stringify({jsonrpc:'2.0',id,result}));
    }catch(e){console.warn('review rejected',e.name,e.code);res.writeHead(403).end();}
}).listen(8443);
