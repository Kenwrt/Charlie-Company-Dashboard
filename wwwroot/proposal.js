(() => {
    const token = location.hash.slice(1);
    history.replaceState(null, "", location.pathname);
    const el = selector => document.querySelector(selector);
    const status = el("#status"), form = el("form"), frame = el("iframe"), download = el("#save");
    let digest;
    async function request(action, data) {
        const response = await fetch("/proposal-api/" + action, {
            method: "POST", credentials: "omit", redirect: "error",
            headers: { "X-Proposal-Access": token, "Content-Type": "application/json" },
            body: JSON.stringify(data || {})
        });
        if (!response.ok) throw response.status;
        return response;
    }
    async function show() {
        form.hidden = frame.hidden = download.hidden = true;
        try {
            if (!/^[a-f0-9]{64}$/i.test(token)) throw 404;
            const view = await (await request("view")).json();
            if (view.state === "Signing") {
                status.textContent = "Signature recorded. Preparing your signed PDF. Reopen your invitation in a few minutes.";
                return;
            }
            const signed = view.state === "Signed";
            if (view.changeNo) {
                document.title = "CentCom | " + view.label;
                el("h1").textContent = "Review " + view.label;
                frame.title = view.label;
                el("button").textContent = "Sign and accept change order";
            }
            const file = await request(signed ? "signed" : "original");
            digest = file.headers.get("X-Proposal-Digest");
            download.href = frame.src = URL.createObjectURL(await file.blob());
            download.download = view.changeNo
                ? "CentCom-CO-" + view.changeNo + (signed ? "-signed.pdf" : ".pdf")
                : signed ? "CentCom-signed.pdf" : "CentCom-proposal.pdf";
            download.textContent = signed ? "Download signed PDF" : "Download " + view.label + " PDF";
            frame.hidden = download.hidden = false;
            if (signed) {
                el("h1").textContent = view.changeNo ? "Signed " + view.label : "Proposal signed";
                status.textContent = "Save your signed copy. Your invitation works for 30 days from signing.";
                return;
            }
            status.textContent = "Please review all pages. Offer expires " + new Date(view.expires).toLocaleString() + ".";
            el("#consentText").textContent = view.consent;
            el("#intentText").textContent = view.intent;
            form.hidden = false;
        } catch {
            status.textContent = "Unable to open this document. Reopen the original invitation or contact the sender for assistance.";
        }
    }
    form.onsubmit = async event => {
        event.preventDefault();
        el("button").disabled = true;
        el("#error").textContent = "Recording signature…";
        try {
            await request("sign", { name: el("#name").value, email: el("#email").value, digest,
                consent: el("#consent").checked, intent: el("#intent").checked });
            window.scrollTo(0,0);
            await show();
        } catch (code) {
            el("#error").textContent = code === 400 ? "Check your name, invitation email and consent." :
                "Unable to confirm signing. Reopen the invitation to check status before trying again.";
            if (code === 400) el("button").disabled = false;
        }
    };
    show();
})();
