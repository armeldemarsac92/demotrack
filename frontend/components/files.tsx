import { Fragment } from "react";
import { showDay, sourceNames, type FileRead } from "@/lib/core";

// Les fichiers d'où vient une liste, avec leur empreinte.
export function FilesRead({ files }: { files: FileRead[] }) {
  return (
    <dl className="metadata">
      {files.map((read) => (
        <Fragment key={read.source}>
          <div><dt>Source</dt><dd>{sourceNames[read.source] ?? read.source}</dd></div>
          <div><dt>Édition</dt><dd>{read.editionOn ? showDay(read.editionOn) : "Non datée"}</dd></div>
          <div className="metadata-full"><dt>Licence</dt><dd>{read.license}</dd></div>
          <div className="metadata-full"><dt>Fichier lu</dt><dd><a className="source-url" href={read.file} rel="noreferrer">{read.file}</a></dd></div>
          <div className="metadata-full"><dt>Empreinte SHA-256 du fichier</dt><dd><code>{read.sha256}</code></dd></div>
        </Fragment>
      ))}
    </dl>
  );
}
