// Full screen player: shows what GET /api/player says, changes on its own when the next
// schedule starts. Meant to run in a browser in kiosk mode.
import { useEffect, useState } from "react";
import VideoItem from "./VideoItem";
import PdfItem from "./PdfItem";
import "./player.css";

const POLL_MS = 2000;
const RETRY_MS = 3000; // skip an item that cannot be shown

function usePlayerState() {
    const [state, setState] = useState({ json: "", zones: [] });

    useEffect(() => {
        let stopped = false;
        let timer;
        const load = async () => {
            try {
                const response = await fetch("/api/player", { cache: "no-store" });
                if (response.ok) {
                    const json = await response.text();
                    // Only a real change re-renders, otherwise videos and slideshows would restart.
                    if (!stopped) setState((old) => (old.json === json ? old : { json, ...JSON.parse(json) }));
                }
            } catch {
                // Agent restarting: keep showing what we have.
            }
            if (!stopped) timer = setTimeout(load, POLL_MS);
        };
        load();
        return () => {
            stopped = true;
            clearTimeout(timer);
        };
    }, []);

    return state;
}

// One area of the screen: a single file, or a looping slideshow.
function Zone({ zone }) {
    const [turn, setTurn] = useState(0); // counts up, so a repeated item starts again
    const count = zone.items.length;
    const item = count ? zone.items[turn % count] : null;
    const next = () => setTurn((t) => t + 1);

    const duration = zone.slideshow && count ? item.durationSeconds : 0;
    useEffect(() => {
        if (!duration) return undefined;
        const timer = setTimeout(() => setTurn((t) => t + 1), duration * 1000);
        return () => clearTimeout(timer);
    }, [duration, turn]);

    const fail = () => setTimeout(next, RETRY_MS);
    const style = { left: `${zone.x}%`, top: `${zone.y}%`, width: `${zone.width}%`, height: `${zone.height}%` };
    // A single item stays mounted; in a slideshow every turn mounts the item again.
    const key = zone.slideshow ? turn : 0;

    return (
        <div className="zone" style={style}>
            {item?.kind === "image" && (
                <img key={key} src={item.url} alt="" style={{ objectFit: item.fit }} onError={fail} />
            )}
            {item?.kind === "video" && (
                <VideoItem
                    key={key}
                    url={item.url}
                    fit={item.fit}
                    // Loops while it is shown for a fixed time (or forever as a single item).
                    loop={!zone.slideshow || item.durationSeconds > 0}
                    onEnded={next}
                    onError={fail}
                />
            )}
            {item?.kind === "pdf" && (
                <PdfItem key={key} url={item.url} fit={item.fit} pageSeconds={item.pdfPageSeconds} onError={fail} />
            )}
        </div>
    );
}

// Background while there is nothing to play (images in public/background).
function background(state) {
    if (!state.json) return ""; // not loaded yet: stay black instead of flashing an image
    if (state.registration) return "waiting-registration";
    if (state.zones.length) return "";
    return state.setup ? "waiting-registration" : "waiting-content";
}

// QR code for the Paneo app, to set the device up over Bluetooth.
function Setup({ setup }) {
    return (
        <div className="setup">
            <img src={setup.qr} alt="" />
            <p>Mit der Paneo-App einrichten</p>
            <p>{setup.name}</p>
            <p className="code">{setup.code.match(/.{1,4}/g).join(" ")}</p>
        </div>
    );
}

export default function Player() {
    const state = usePlayerState();

    return (
        <div className={`player ${background(state)}`}>
            {state.registration && (
                <div className="notice">
                    <div className="card">
                        <p>Wartet auf Freigabe im Management</p>
                        <p className="fingerprint">{state.registration.fingerprint}</p>
                        <p>{state.registration.deviceName}</p>
                        {state.setup && <Setup setup={state.setup} />}
                    </div>
                </div>
            )}
            {background(state) === "waiting-content" && (
                <div className="notice">
                    <div className="card">
                        <p>Warte auf neue Inhalte</p>
                    </div>
                </div>
            )}
            {!state.registration && state.setup && !state.zones.length && (
                <div className="notice">
                    <div className="card">
                        <Setup setup={state.setup} />
                    </div>
                </div>
            )}
            {state.zones.map((zone, i) => (
                // A new schedule (or a new occurrence) starts every zone from the beginning.
                <Zone key={`${state.scheduleId}:${state.startUnixMs}:${i}:${JSON.stringify(zone)}`} zone={zone} />
            ))}
            {!state.registration && state.setup && state.zones.length > 0 && (
                <div className="notice setup-corner">
                    <div className="card">
                        <Setup setup={state.setup} />
                    </div>
                </div>
            )}
        </div>
    );
}
