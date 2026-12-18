import { XMLValidator } from "fast-xml-parser";
import { ObjectType } from "models/objectType";
import { templates } from "templates/templates";

export enum ReturnElements {
  All = "all",
  IdOnly = "idOnly",
  HeaderOnly = "headerOnly",
  DataOnly = "dataOnly",
  StationLocationOnly = "stationLocationOnly",
  LatestChangeOnly = "latestChangeOnly",
  Requested = "requested",
  None = ""
}

export enum StoreFunction {
  GetFromStore = "GetFromStore",
  AddToStore = "AddToStore",
  DeleteFromStore = "DeleteFromStore",
  UpdateInStore = "UpdateInStore"
}

export enum TemplateObjects {
  Attachment = "attachment",
  BhaRun = "bhaRun",
  CementJob = "cementJob",
  ChangeLog = "changeLog",
  ConvCore = "convCore",
  DataWorkOrder = "dataWorkOrder",
  DrillReport = "drillReport",
  FluidsReport = "fluidsReport",
  FormationMarker = "formationMarker",
  Log = "log",
  Message = "message",
  MudLog = "mudLog",
  ObjectGroup = "objectGroup",
  OpsReport = "opsReport",
  Rig = "rig",
  Risk = "risk",
  SidewallCore = "sidewallCore",
  StimJob = "stimJob",
  SurveyProgram = "surveyProgram",
  Target = "target",
  ToolErrorModel = "toolErrorModel",
  ToolErrorTermSet = "toolErrorTermSet",
  Trajectory = "trajectory",
  Tubular = "tubular",
  WbGeometry = "wbGeometry",
  Well = "well",
  Wellbore = "wellbore"
}

export const ObjectTypeToTemplateObject: Record<ObjectType, TemplateObjects> = {
  [ObjectType.BhaRun]: TemplateObjects.BhaRun,
  [ObjectType.ChangeLog]: TemplateObjects.ChangeLog,
  [ObjectType.DataWorkOrder]: TemplateObjects.DataWorkOrder,
  [ObjectType.FluidsReport]: TemplateObjects.FluidsReport,
  [ObjectType.FormationMarker]: TemplateObjects.FormationMarker,
  [ObjectType.Log]: TemplateObjects.Log,
  [ObjectType.Message]: TemplateObjects.Message,
  [ObjectType.MudLog]: TemplateObjects.MudLog,
  [ObjectType.Rig]: TemplateObjects.Rig,
  [ObjectType.Risk]: TemplateObjects.Risk,
  [ObjectType.Trajectory]: TemplateObjects.Trajectory,
  [ObjectType.Tubular]: TemplateObjects.Tubular,
  [ObjectType.WbGeometry]: TemplateObjects.WbGeometry
};

export interface QueryTemplatePreset {
  templateObject: TemplateObjects;
  wellUid?: string;
  wellboreUid?: string;
  objectUid?: string;
  storeFunction?: StoreFunction;
  returnElements?: ReturnElements;
  optionsIn?: string;
}

export const getQueryTemplateWithPreset = (
  templatePreset: QueryTemplatePreset
): string | undefined => {
  if (!templatePreset) return null;
  const { wellUid, wellboreUid, objectUid, templateObject, returnElements } =
    templatePreset;
  let template = getQueryTemplate(templateObject, returnElements);
  if (!template) return null;
  if (objectUid) {
    template = template.replace(
      /uidWell="" uidWellbore="" uid=""/g,
      `uidWell="${wellUid ?? ""}" uidWellbore="${
        wellboreUid ?? ""
      }" uid="${objectUid}"`
    );
  } else if (wellboreUid) {
    template = template.replace(
      /uidWell="" uid=""/g,
      `uidWell="${wellUid ?? ""}" uid="${wellboreUid}"`
    );
  } else if (wellUid) {
    template = template.replace(/<well uid="">/g, `<well uid="${wellUid}">`);
  }
  return template;
};

export const getQueryTemplate = (
  templateObject: TemplateObjects,
  returnElements: ReturnElements
): string | undefined => {
  if (returnElements === ReturnElements.IdOnly) {
    if (
      templateObject === TemplateObjects.Well ||
      templateObject === TemplateObjects.Wellbore ||
      templateObject === TemplateObjects.ChangeLog ||
      templateObject === TemplateObjects.DataWorkOrder
    ) {
      return templates[templateObject + "IdOnly"];
    } else {
      return templates.objectIdOnly.replaceAll("object", templateObject);
    }
  } else if (
    returnElements === ReturnElements.DataOnly &&
    (templateObject === TemplateObjects.Log ||
      templateObject === TemplateObjects.MudLog ||
      templateObject === TemplateObjects.Trajectory)
  ) {
    return templates[templateObject + "DataOnly"];
  } else if (
    returnElements === ReturnElements.HeaderOnly &&
    (templateObject === TemplateObjects.Log ||
      templateObject === TemplateObjects.MudLog ||
      templateObject === TemplateObjects.Trajectory)
  ) {
    return templates[templateObject + "HeaderOnly"];
  } else if (
    returnElements === ReturnElements.StationLocationOnly &&
    templateObject === TemplateObjects.Trajectory
  ) {
    return templates[templateObject + "StationLocationOnly"];
  } else {
    return templates[templateObject];
  }
};

const XML_SPACE_NAMESPACE = "http://www.w3.org/XML/1998/namespace";

type XmlValidationResult = {
  document: XMLDocument | null;
  error: string | null;
};

let browserParserErrorNamespace: string | null | undefined;

const getBrowserParserErrorNamespace = (): string | null => {
  if (browserParserErrorNamespace === undefined) {
    const invalidXml = new DOMParser().parseFromString("<", "application/xml");
    browserParserErrorNamespace =
      invalidXml.getElementsByTagName("parsererror")[0]?.namespaceURI ?? null;
  }
  return browserParserErrorNamespace;
};

const validateXml = (xml: string): XmlValidationResult => {
  const validationResult = XMLValidator.validate(xml);
  if (validationResult !== true) {
    const { msg, line, col } = validationResult.err;
    return {
      document: null,
      error: `${msg} (line ${line}, column ${col})`
    };
  }

  const document = new DOMParser().parseFromString(xml, "application/xml");
  const parserErrorNamespace = getBrowserParserErrorNamespace();
  const parserError =
    parserErrorNamespace === null
      ? null
      : document.getElementsByTagNameNS(parserErrorNamespace, "parsererror")[0];
  if (parserError) {
    return {
      document: null,
      error: parserError.textContent?.trim() || "Invalid XML."
    };
  }

  return { document, error: null };
};

const indentElementChildren = (
  element: Element,
  depth: number,
  inheritedPreserveSpace: boolean
) => {
  const xmlSpace = element.getAttributeNS(XML_SPACE_NAMESPACE, "space");
  const preserveSpace =
    xmlSpace === "preserve" ||
    (xmlSpace !== "default" && inheritedPreserveSpace);
  const childNodes = Array.from(element.childNodes);

  childNodes
    .filter((child): child is Element => child.nodeType === Node.ELEMENT_NODE)
    .forEach((child) => indentElementChildren(child, depth + 1, preserveSpace));

  const isMarkupNode = (node: ChildNode) =>
    node.nodeType === Node.ELEMENT_NODE ||
    node.nodeType === Node.COMMENT_NODE ||
    node.nodeType === Node.PROCESSING_INSTRUCTION_NODE;
  const isWhitespaceTextNode = (node: ChildNode) =>
    node.nodeType === Node.TEXT_NODE &&
    /^[\t\n\r ]*$/.test(node.nodeValue ?? "");
  const markupNodes = childNodes.filter(isMarkupNode);
  const containsOnlyMarkupAndWhitespace = childNodes.every(
    (child) => isMarkupNode(child) || isWhitespaceTextNode(child)
  );
  if (
    preserveSpace ||
    !containsOnlyMarkupAndWhitespace ||
    markupNodes.length === 0
  )
    return;

  const document = element.ownerDocument;
  childNodes
    .filter(isWhitespaceTextNode)
    .forEach((whitespaceNode) => element.removeChild(whitespaceNode));

  markupNodes.forEach((child, index) => {
    element.insertBefore(
      document.createTextNode(`\n${"  ".repeat(depth + 1)}`),
      child
    );
    if (index === markupNodes.length - 1) {
      element.appendChild(document.createTextNode(`\n${"  ".repeat(depth)}`));
    }
  });
};

export const formatXml = (xml: string): string => {
  const { document, error } = validateXml(xml);
  if (error || !document?.documentElement) return xml;

  indentElementChildren(document.documentElement, 0, false);
  return new XMLSerializer().serializeToString(document);
};

export const getParserError = (xml: string): string | null =>
  validateXml(xml).error;
