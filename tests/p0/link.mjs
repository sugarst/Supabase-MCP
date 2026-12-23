import assert from 'node:assert/strict';
const actors=JSON.parse(process.env.ACTORS);
for(const a of actors){
    const request=async(t,path,body)=> (await fetch('https://api/pilot/'+path,{method:'POST',
        headers:{authorization:'Bearer '+t,'content-type':'application/json'},body:JSON.stringify(body)})).status;
    const login={email:a.email,password:process.env.PASSWORD};
    assert.equal(await request(a.access,'mcp',{}),403);
    assert.equal(await request(a.wrong,'link',login),403);
    assert.equal(await request(a.access,'link',{...login,password:'invalid'}),403,'invalid Supabase credentials');
    if(a===actors[1])assert.equal(await request(a.access,'link',{...login,email:actors[0].email}),409,'duplicate data subject');
    for(const t of [a.access,a.restricted]){
        assert.equal(await request(t,'link',login),204,'link');
        assert.equal(await request(t,'link',login),409,'duplicate link');
    }
}
console.log('PASS explicit account binding, duplicate and wrong audience rejected');
