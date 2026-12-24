// Disposable GoTrue fault fixture. Only loopback callers can arm faults. No credential logging.
import {createServer, request} from 'node:http';
let mode='normal', attempts=0, completions=0, resume;
createServer((req,res)=>{
    if(req.method!=='POST')return res.writeHead(405).end();
    const cmd=req.url.slice(1);
    if(cmd==='release') resume?.();
    else if(['normal','drop','hold','user','slow'].includes(cmd)) {
        resume?.();
        mode=cmd;
        attempts=completions=0;
    } else if(cmd!=='status')return res.writeHead(404).end();
    res.end(JSON.stringify({attempts,completions,paused:!!resume}));
}).listen(9777,'127.0.0.1');
createServer((req,res)=>{
    const refresh=req.url==='/token?grant_type=refresh_token';
    if(refresh) attempts++;
    const upstream=request({host:'127.0.0.1',port:9999,path:req.url,method:req.method,headers:req.headers},
      async reply=>{
        const chunks=[];
        for await(const part of reply)chunks.push(part);
        if(refresh && reply.statusCode===200){
            completions++;
            if(mode==='drop'){res.destroy();return;}
        }
        if((refresh && mode==='hold') || (req.url==='/user' && ['user','slow'].includes(mode))){
            mode='normal';
            await new Promise(resolve=>{
                const timer=setTimeout(()=>resume?.(),7000);
                resume=()=>{clearTimeout(timer);resume=undefined;resolve();};
            });
        }
        res.writeHead(reply.statusCode,reply.headers);
        res.end(Buffer.concat(chunks));
      });
    upstream.on('error',()=>res.writeHead(502).end());
    req.pipe(upstream);
}).listen(9778,'127.0.0.1');
