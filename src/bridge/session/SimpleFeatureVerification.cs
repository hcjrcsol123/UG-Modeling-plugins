using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;

namespace NxSketchMcp.M2
{
    internal static class SimpleFeatureVerification
    {
        public static int VerifyUpdate(Session session, Session.UndoMarkId mark)
        {
            if (session == null)
            {
                throw new M2ModelException("SESSION_UNAVAILABLE", "NX session is unavailable for update verification.");
            }
            Update updateManager = session.UpdateManager;
            if (updateManager == null)
            {
                throw new M2ModelException("UPDATE_FAILED", "NX UpdateManager is unavailable.");
            }
            return updateManager.DoUpdate(mark);
        }

        public static void VerifyBodiesConsistent(IEnumerable<Body> bodies)
        {
            if (bodies == null)
            {
                return;
            }
            UFSession uf = null;
            foreach (Body body in bodies)
            {
                if (body == null)
                {
                    continue;
                }
                string tagText = "<unknown>";
                try
                {
                    Tag tag = body.Tag;
                    if (tag == Tag.Null)
                    {
                        throw new M2ModelException("BODY_INCONSISTENT", "Feature body has a null tag.");
                    }
                    tagText = tag.ToString();
                    if (uf == null)
                    {
                        uf = UFSession.GetUFSession();
                    }
                    int status = uf.Obj.AskStatus(tag);
                    if (status != UFConstants.UF_OBJ_ALIVE)
                    {
                        throw new M2ModelException(
                            "BODY_INCONSISTENT",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Feature body tag {0} is not alive (status {1}).",
                                tagText,
                                status));
                    }
                    if (!body.IsSolidBody && !body.IsSheetBody)
                    {
                        throw new M2ModelException(
                            "BODY_INCONSISTENT",
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Feature body tag {0} is neither a solid body nor a sheet body.",
                                tagText));
                    }
                }
                catch (M2ModelException)
                {
                    throw;
                }
                catch (NXException ex)
                {
                    throw new M2ModelException(
                        "BODY_INCONSISTENT",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Failed to verify feature body tag {0}: NX error {1}.",
                            tagText,
                            ex.ErrorCode));
                }
            }
        }

        public static void RefreshViews(Part part)
        {
            if (part == null)
            {
                return;
            }
            try
            {
                ViewCollection views = part.Views;
                if (views != null)
                {
                    views.Refresh();
                }
            }
            catch
            {
                // View refresh is best-effort and must never break a valid modeling commit.
            }
        }

        public static Body[] GetFeatureBodies(Feature feature)
        {
            if (feature == null)
            {
                return new Body[0];
            }
#if UG11_DIRECT || UG11_EXPERIMENTAL || UG11_NATIVE_TRIAL
            BodyFeature bodyFeature = feature as BodyFeature;
            if (bodyFeature == null)
            {
                return new Body[0];
            }
            Body[] bodies = bodyFeature.GetBodies();
            return bodies != null ? bodies : new Body[0];
#else
            Body[] bodies = feature.GetBodies();
            return bodies != null ? bodies : new Body[0];
#endif
        }

        public static bool IsPartModified(Part part)
        {
            if (part == null)
            {
                return false;
            }
#if UG11_DIRECT || UG11_EXPERIMENTAL || UG11_NATIVE_TRIAL
            if (part.Tag == Tag.Null)
            {
                return false;
            }
            return UFSession.GetUFSession().Part.IsModified(part.Tag);
#else
            return part.IsModified;
#endif
        }

        public static void CommitAndVerify(
            Session session,
            Part part,
            Session.UndoMarkId mark,
            Feature feature,
            string featureName)
        {
            if (session == null)
            {
                throw new M2ModelException("SESSION_UNAVAILABLE", "NX session is unavailable for commit and verification.");
            }
            try
            {
                NxFeatureNameHelper.Apply(feature, featureName);
                int updateErrors = VerifyUpdate(session, mark);
                if (updateErrors > 0)
                {
                    throw new M2ModelException(
                        "UPDATE_FAILED",
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "NX update failed with {0} error(s); rolled back to undo mark.",
                            updateErrors));
                }
                if (feature != null)
                {
                    VerifyBodiesConsistent(GetFeatureBodies(feature));
                }
            }
            catch
            {
                TryUndoToMark(session, mark, "SimpleFeatureVerification rollback");
                throw;
            }
            RefreshViews(part);
        }

        private static void TryUndoToMark(Session session, Session.UndoMarkId mark, string name)
        {
            if (session == null)
            {
                return;
            }
            try
            {
                session.UndoToMark(mark, name);
            }
            catch
            {
                // Preserve the original failure when rollback itself reports an error.
            }
        }
    }
}
