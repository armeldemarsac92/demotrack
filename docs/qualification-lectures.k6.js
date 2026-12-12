import http from "k6/http";
import { sleep } from "k6";
import exec from "k6/execution";
import { Rate, Trend } from "k6/metrics";

const baseUrl = __ENV.DEMOTRACK_LOAD_URL || "http://127.0.0.1:5187";
const person = "/entities/2d61e90f-1521-8c74-815e-7db20115cd63";
const service = "ff407e1a-3723-82d7-8037-5e8d85cfa320";
const relatedService = "3b4d974e-688e-8166-8fd9-fe71fee6b913";
const graphLimits = "view=summary&maxDepth=2&maxNodes=30&maxEdges=50";
const careerMode = __ENV.DEMOTRACK_LOAD_CAREER || "cabinet-to-lobbying";
const evidenceEdge = __ENV.DEMOTRACK_LOAD_EVIDENCE_EDGE;
const readLatency = new Trend("read_latency", true);
const cachedResponse = new Rate("cached_response");

if (evidenceEdge && !/^[1-9][0-9]*$/.test(evidenceEdge)) {
  throw new Error("DEMOTRACK_LOAD_EVIDENCE_EDGE must be a positive graph edge ID");
}

const evidenceBytes = evidenceEdge ? new Trend("edge_evidence_bytes") : null;
const targets = evidenceEdge ? [["edge-evidence", `/graph/edges/${evidenceEdge}/evidence`]] : [
  ["person-profile", person],
  ["organization-profile", "/entities/0040ea1d-3c5d-8a50-8e41-845ccd846289"],
  ["chronology", `${person}/chronology?limit=20`],
  ["text-search", "/search?q=Antoine%20Golliot&kind=person&limit=20"],
  ["faceted-search", "/search?kind=person&career=institutional&sector=public&fromYear=2020&toYear=2026&limit=20"],
  ["shared-employers", "/shared-employers?limit=10"],
  ["career-transition", `/search?kind=person&career=${encodeURIComponent(careerMode)}&limit=20`],
  ["direct-relationships", `/entities/${service}/relationships?limit=20`],
  ["graph-expansion", `/graph/${service}/expand?${graphLimits}`],
  ["bounded-path", `/graph/path?fromId=${service}&toId=${relatedService}&${graphLimits}`],
];

export const options = { discardResponseBodies: true, summaryTrendStats: ["med", "p(95)", "p(99)"] };

export default function () {
  const user = exec.vu.idInTest - 1;
  const iteration = exec.vu.iterationInScenario;
  if (iteration === 0) {
    sleep(((user * 173) % 600) / 100);
  }

  const [name, path] = targets[(user + iteration) % targets.length];
  const started = Date.now();
  const response = http.get(`${baseUrl}/api/canonical${path}`, {
    tags: { name },
    timeout: "20s",
    responseType: evidenceEdge ? "binary" : "none",
  });
  readLatency.add(Date.now() - started, { name, status: String(response.status) });
  cachedResponse.add(response.headers.Age !== undefined, { name });
  if (evidenceBytes && response.status === 200) {
    evidenceBytes.add(response.body.byteLength);
  }
  sleep(3 + ((user * 173 + iteration * 137) % 400) / 100);
}
