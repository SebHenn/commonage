// Forms marked with data-confirm ask before they are sent, for actions that cannot be undone.
// The question is an attribute rather than inline script, so any text in any language is safe in it.
// Without this script, the server asks on a page of its own, until a post comes with "confirmed".
document.addEventListener('submit', event => {
    const form = event.target;
    const question = form.dataset?.confirm;
    if (!question)
        return;
    if (!window.confirm(question)) {
        event.preventDefault();
        return;
    }
    const confirmed = document.createElement('input');
    confirmed.type = 'hidden';
    confirmed.name = 'confirmed';
    confirmed.value = 'true';
    form.append(confirmed);
});

// A form that came back with errors: the summary of them gets the focus, so it is read out and in view.
document.querySelector('[data-focus-on-load]')?.focus();

// Links each field to its error message, so a screen reader also reads messages that appear without a page load.
for (const message of document.querySelectorAll('[data-valmsg-for]')) {
    if (!message.id)
        message.id = `${message.dataset.valmsgFor.replaceAll('.', '_')}-error`;
    for (const field of document.getElementsByName(message.dataset.valmsgFor)) {
        if (field.type === 'hidden')
            continue;
        const described = field.getAttribute('aria-describedby')?.split(' ') ?? [];
        if (!described.includes(message.id))
            field.setAttribute('aria-describedby', [...described, message.id].join(' '));
    }
}

// A required checkbox. ASP.NET's validation leaves checkboxes out, and sending the form to find out would lose chosen files.
document.addEventListener('change', event => {
    if (event.target.matches?.('input[type=checkbox][data-required-message]') && event.target.checked)
        event.target.removeAttribute('aria-invalid');
});
document.addEventListener('submit', event => {
    let first = true;
    for (const box of event.target.querySelectorAll('input[type=checkbox][data-required-message]')) {
        if (box.checked)
            continue;
        event.preventDefault();
        box.setAttribute('aria-invalid', 'true');
        // The first one gets the focus, which also scrolls it into view: nothing else on the page would show what is missing.
        const focus = first;
        first = false;
        // Later, because ASP.NET's validation runs next and empties the message of a field it finds valid.
        setTimeout(() => {
            const message = event.target.querySelector(`[data-valmsg-for="${box.name}"]`);
            if (message) {
                message.setAttribute('role', 'alert');
                message.textContent = box.dataset.requiredMessage;
            }
            if (focus)
                box.focus();
        });
    }
}, true);

// A form sent once stays sent: a second click would upload everything again, or look like someone else's change.
document.addEventListener('submit', event => {
    const form = event.target;
    if (!form.hasAttribute('data-send-once'))
        return;
    if (form.dataset.sending) {
        event.preventDefault();
        return;
    }
    if (event.defaultPrevented)
        return;
    form.dataset.sending = 'true';
    // Later, because a button disabled now would leave its value out of what is sent.
    setTimeout(() => form.querySelectorAll('button[type=submit]').forEach(button => { button.disabled = true; }));
});
// The back button can bring a page back exactly as it was left.
window.addEventListener('pageshow', () => {
    for (const form of document.querySelectorAll('form[data-send-once]')) {
        delete form.dataset.sending;
        form.querySelectorAll('button[type=submit]').forEach(button => { button.disabled = false; });
    }
});

// Suggests names of people while a curator types one on an item's page. Without JavaScript, the step after sending asks instead.
for (const input of document.querySelectorAll('input[data-person-suggest]')) {
    const list = document.getElementById(input.getAttribute('list'));
    let timer;
    let latest = 0;
    input.addEventListener('input', () => {
        clearTimeout(timer);
        timer = setTimeout(async () => {
            const asked = ++latest;
            const text = input.value.trim();
            if (!text) {
                list.replaceChildren();
                return;
            }
            try {
                const response = await fetch(`${input.dataset.personSuggest}&q=${encodeURIComponent(text)}`);
                if (!response.ok || asked !== latest)
                    return;
                const names = await response.json();
                list.replaceChildren(...names.map(name => {
                    const option = document.createElement('option');
                    option.value = name;
                    return option;
                }));
            } catch {
                // Only a convenience: the name is looked up when the form is sent.
            }
        }, 250);
    });
}

// Says how a date will be understood while it is typed. Without JavaScript, the form says so after sending.
for (const input of document.querySelectorAll('input[data-date-result]')) {
    const result = document.getElementById(input.dataset.dateResult);
    let timer;
    let latest = 0;
    const check = () => {
        clearTimeout(timer);
        timer = setTimeout(async () => {
            const asked = ++latest;
            const text = input.value.trim();
            if (!text) {
                result.textContent = '';
                result.classList.remove('text-danger');
                return;
            }
            try {
                const response = await fetch(`/date-check?text=${encodeURIComponent(text)}`);
                if (!response.ok || asked !== latest)
                    return;
                const answer = await response.json();
                result.textContent = answer.message;
                result.classList.toggle('text-danger', !answer.understood);
            } catch {
                // Only a convenience: the form still checks the date when it is sent.
            }
        }, 400);
    };
    input.addEventListener('input', check);
    // A date filled in by a script, which is not someone typing and so nothing to warn about when leaving.
    input.addEventListener('date-filled', check);
}

// The browser's own file control speaks the browser's language, not the page's. This one speaks the page's.
for (const input of document.querySelectorAll('input[type=file][data-choose-text]')) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'btn btn-outline-primary';
    button.textContent = input.dataset.chooseText;
    button.addEventListener('click', () => input.click());

    const chosen = document.createElement('span');
    chosen.id = `${input.id}-chosen`;
    chosen.className = 'text-break align-self-center';
    chosen.setAttribute('role', 'status');
    chosen.textContent = input.dataset.noneText;
    button.setAttribute('aria-describedby', chosen.id);

    const picker = document.createElement('span');
    picker.className = 'd-flex flex-wrap gap-2';
    picker.append(button, chosen);
    input.after(picker);

    input.classList.remove('form-control', 'w-auto');
    input.classList.add('visually-hidden');
    input.tabIndex = -1;
    input.addEventListener('change', () => {
        const names = [...input.files].map(file => file.name);
        chosen.textContent = names.length > 5 && input.dataset.countText
            ? input.dataset.countText.replace('{0}', names.length)
            : names.join(', ') || input.dataset.noneText;
    });
}

// Copying and sharing. navigator.clipboard only exists on HTTPS, and a browser can refuse it, so there is an older way too.
async function copyText(text) {
    try {
        await navigator.clipboard.writeText(text);
        return true;
    } catch {
        const area = document.createElement('textarea');
        area.value = text;
        area.className = 'visually-hidden';
        document.body.append(area);
        area.select();
        const copied = document.execCommand('copy');
        area.remove();
        return copied;
    }
}

function sayDone(button, done) {
    const status = document.getElementById(button.getAttribute('aria-describedby'));
    if (status)
        status.textContent = done ? button.dataset.doneText : '';
}

for (const button of document.querySelectorAll('button[data-copy-from]')) {
    button.hidden = false;
    button.addEventListener('click', async () => {
        const source = document.getElementById(button.dataset.copyFrom);
        sayDone(button, await copyText(source instanceof HTMLInputElement ? source.value : source.textContent));
    });
}

// A button that prints the page. Without JavaScript the browser's own print command does the same.
for (const button of document.querySelectorAll('button[data-print]')) {
    button.hidden = false;
    button.addEventListener('click', () => window.print());
}

// A phone offers its own list of where to share to. Anywhere else, the link is copied.
for (const button of document.querySelectorAll('button[data-share]')) {
    button.hidden = false;
    button.addEventListener('click', async () => {
        const shared = { title: button.dataset.shareTitle, url: button.dataset.share };
        if (navigator.share && navigator.canShare?.(shared)) {
            try {
                await navigator.share(shared);
            } catch {
                // They changed their mind, which is no mistake.
            }
            return;
        }
        sayDone(button, await copyText(button.dataset.share));
    });
}

// A box to tick all boxes of a list. It only exists with JavaScript, because only JavaScript can make it work.
for (const all of document.querySelectorAll('input[data-tick-all]')) {
    const boxes = () => [...document.getElementsByName(all.dataset.tickAll)];
    all.hidden = false;
    all.addEventListener('change', () => boxes().forEach(box => { box.checked = all.checked; }));
    document.addEventListener('change', event => {
        if (event.target.name === all.dataset.tickAll)
            all.checked = boxes().every(box => box.checked);
    });
}

// The language menu closes like any other menu: by clicking elsewhere or pressing Escape.
document.addEventListener('click', event => {
    for (const menu of document.querySelectorAll('details.language-picker[open]')) {
        if (!menu.contains(event.target))
            menu.open = false;
    }
});
document.addEventListener('keydown', event => {
    if (event.key === 'Escape')
        document.querySelectorAll('details.language-picker[open]').forEach(menu => { menu.open = false; });
});

// A choice in a list takes effect at once. Without JavaScript, the form's button does the same.
document.addEventListener('change', event => {
    if (event.target.hasAttribute('data-autosubmit'))
        event.target.form.requestSubmit();
});

// Forms marked with data-warn-unsaved make the browser ask before the page is left with changes that nobody saved,
// whether by a link, the language switch or another form on the page. Sending the form itself is not leaving.
// data-warn-unsaved="dirty" means the page came back from the server with text that is still not saved.
const unsavedForms = new Set(document.querySelectorAll('form[data-warn-unsaved="dirty"]'));
let sendingUnsavedForm = false;

for (const type of ['input', 'change']) {
    document.addEventListener(type, event => {
        if (event.target.form?.hasAttribute('data-warn-unsaved'))
            unsavedForms.add(event.target.form);
    });
}
// If validation stopped the form from being sent, the person's next step counts as leaving again.
for (const type of ['pointerdown', 'keydown'])
    document.addEventListener(type, () => { sendingUnsavedForm = false; }, true);
document.addEventListener('submit', event => {
    if (unsavedForms.has(event.target))
        sendingUnsavedForm = true;
});
window.addEventListener('beforeunload', event => {
    // A form sent by a script takes the attribute away when it is done.
    if ([...unsavedForms].some(form => form.hasAttribute('data-warn-unsaved')) && !sendingUnsavedForm)
        event.preventDefault();
});

// Zoom: the buttons are hidden until here. The viewer (OpenSeadragon and zoom.js) is fetched on the first press, not before.
{
    const zoomButtons = document.querySelectorAll('button[data-zoom]');
    let viewerLoaded = null;
    const addScript = source => new Promise((resolve, reject) => {
        const script = document.createElement('script');
        script.src = source;
        script.onload = resolve;
        script.onerror = () => reject(new Error(source));
        document.head.append(script);
    });
    if (typeof HTMLDialogElement === 'function') {
        for (const button of zoomButtons) {
            button.hidden = false;
            button.addEventListener('click', async () => {
                try {
                    viewerLoaded ??= addScript('/lib/openseadragon/openseadragon.min.js').then(() => addScript('/js/zoom.js'));
                    await viewerLoaded;
                    window.CommonageZoom.open(button);
                } catch {
                    viewerLoaded = null;
                    button.hidden = true;
                }
            });
        }
    }
}

// Show password: typing one blind on a phone is where most people fail. One box per form shows or hides all its password fields.
// The label is an attribute of <body>, so it comes in the reader's language. Without this script nothing changes.
{
    const label = document.body.dataset.showPassword;
    let count = 0;
    for (const form of document.querySelectorAll('form')) {
        const fields = [...form.querySelectorAll('input[type=password]')];
        if (!label || fields.length === 0)
            continue;
        const box = document.createElement('input');
        box.type = 'checkbox';
        box.id = `show-password-${count++}`;
        box.className = 'form-check-input';
        const text = document.createElement('label');
        text.htmlFor = box.id;
        text.className = 'form-check-label';
        text.textContent = label;
        const row = document.createElement('div');
        row.className = 'form-check mb-3';
        row.append(box, text);
        const last = fields.at(-1);
        (last.closest('.mb-3') ?? last).after(row);
        box.addEventListener('change', () => {
            for (const field of fields)
                field.type = box.checked ? 'text' : 'password';
        });
    }
}

// The bin: each section has a bar with "Select all", how many are ticked, and buttons that need a choice first.
// Without this script the boxes and buttons still work: the server answers an empty choice with a message.
for (const bar of document.querySelectorAll('form[data-bulk]')) {
    const boxes = [...document.querySelectorAll(`input[type=checkbox][data-bulk-item="${bar.dataset.bulk}"]`)];
    const all = bar.querySelector('[data-bulk-all]');
    const count = bar.querySelector('[data-bulk-count]');
    const buttons = [...bar.querySelectorAll('[data-bulk-action]')];
    const language = document.documentElement.lang || undefined;
    // The text is an ICU plural, as the page holds it: {0, plural, one {# selected} other {# selected}}.
    const say = number => (bar.dataset.countText ?? '').replace(/\{\d+, plural,((?:\s*[=\w]+\s*\{[^{}]*\})+)\s*\}/g, (_, branches) => {
        const found = {};
        for (const branch of branches.matchAll(/([=\w]+)\s*\{([^{}]*)\}/g))
            found[branch[1]] = branch[2];
        const chosen = found[`=${number}`] ?? found[new Intl.PluralRules(language).select(number)] ?? found.other ?? '';
        return chosen.replaceAll('#', number.toLocaleString(language));
    });
    const update = () => {
        const ticked = boxes.filter(box => box.checked).length;
        count.textContent = ticked > 0 ? say(ticked) : '';
        for (const button of buttons)
            button.disabled = ticked === 0;
        if (all) {
            all.checked = ticked === boxes.length;
            all.indeterminate = ticked > 0 && ticked < boxes.length;
        }
    };
    all?.closest('[data-bulk-all-row]')?.removeAttribute('hidden');
    all?.addEventListener('change', () => {
        for (const box of boxes)
            box.checked = all.checked;
        update();
    });
    for (const box of boxes)
        box.addEventListener('change', update);
    update();
}
