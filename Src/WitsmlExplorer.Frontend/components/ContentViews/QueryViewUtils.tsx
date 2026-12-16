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

const XML_PARSER_ERROR_NAMESPACE =
  "http://www.mozilla.org/newlayout/xml/parsererror.xml";
const XML_SPACE_NAMESPACE = "http://www.w3.org/XML/1998/namespace";

const getXmlDocument = (xml: string): XMLDocument =>
  new DOMParser().parseFromString(xml, "application/xml");

const getParserErrorFromDocument = (xmlDoc: XMLDocument): string | null => {
  const parserError = xmlDoc
    .getElementsByTagNameNS(XML_PARSER_ERROR_NAMESPACE, "parsererror")
    .item(0);
  return parserError?.textContent?.trim() || null;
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

  const containsOnlyMarkup = childNodes.every(
    (child) =>
      child.nodeType === Node.ELEMENT_NODE ||
      child.nodeType === Node.COMMENT_NODE ||
      child.nodeType === Node.PROCESSING_INSTRUCTION_NODE
  );
  if (preserveSpace || !containsOnlyMarkup || childNodes.length === 0) return;

  const document = element.ownerDocument;
  childNodes.forEach((child, index) => {
    element.insertBefore(
      document.createTextNode(`\n${"  ".repeat(depth + 1)}`),
      child
    );
    if (index === childNodes.length - 1) {
      element.appendChild(document.createTextNode(`\n${"  ".repeat(depth)}`));
    }
  });
};

export const formatXml = (xml: string): string => {
  const xmlDoc = getXmlDocument(xml);
  if (getParserErrorFromDocument(xmlDoc)) return xml;

  const root = xmlDoc.documentElement;
  if (!root) return xml;

  indentElementChildren(root, 0, false);
  return new XMLSerializer().serializeToString(xmlDoc);
};

export const getParserError = (xml: string): string | null =>
  getParserErrorFromDocument(getXmlDocument(xml));
