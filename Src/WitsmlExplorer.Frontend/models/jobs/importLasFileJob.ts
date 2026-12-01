import ObjectReference from "models/jobs/objectReference";

export default interface ImportLasFileJob {
  targetLog: ObjectReference;
  uploadId: string;
  mnemonics: string[];
  /** Optional date-fns format used to parse the time index during LAS import. */
  dateTimeFormat: string | null;
}
