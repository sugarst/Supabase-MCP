// Resolve the subject via PostgREST, which verifies the caller's original JWT.
Deno.serve(async req => {
    if (new URL(req.url).pathname !== "/whoami") return new Response(null, { status: 404 });
    if ((await req.json()).probe !== "phase1") return new Response(null, { status: 400 });
    const response = await fetch("http://rest:3000/orders?select=user_id&limit=1", {
        headers: { Authorization: req.headers.get("Authorization") ?? "" }
    });
    if (!response.ok) return new Response(null, { status: 403 });
    const rows = await response.json();
    return Response.json({ subject: rows[0]?.user_id });
});
