using System;
using Colossal.UI.Binding;
using ElectionAtlas.Model;

namespace ElectionAtlas.Systems
{
    public partial class ElectionsUISystem
    {
        private RawValueBinding m_PartyEditor;
        [KeepOnReload] private Party[] m_EditorParties;
        [KeepOnReload] private int m_EditorRevision;
        [KeepOnReload] private string m_EditorMessage = "";

        private void BindPartyEditor()
        {
            m_EditorParties = m_Elections.CurrentParties();
            AddBinding(m_PartyEditor = new RawValueBinding(kGroup, "partyEditor", Guarded("partyEditor", WritePartyEditor)));
            AddBinding(new TriggerBinding<int, string>(kGroup, "saveParties", SaveCityParties));
            AddBinding(new TriggerBinding<int, string>(kGroup, "saveDefaultParties", SaveDefaultParties));
        }

        private void RefreshPartyEditor()
        {
            var parties = m_Elections.CurrentParties();
            if (!ReferenceEquals(parties, m_EditorParties)) UpdatePartyEditor(parties, "");
        }

        private void UpdatePartyEditor(Party[] parties, string message)
        {
            m_EditorParties = parties;
            m_EditorRevision++;
            m_EditorMessage = message;
            m_PartyEditor.Update();
            Invalidate();
        }

        /// <summary>Save lineup: the draft becomes this city's lineup.</summary>
        private void SaveCityParties(int revision, string draft) => SubmitDraft(revision, draft, parties =>
        {
            m_Elections.SetCityParties(parties);
            bool kept = Mod.Settings?.SaveElectionData ?? true;
            UpdatePartyEditor(m_Elections.CurrentParties(), kept
                ? "Party lineup saved for this city. Future polls and elections use it, and your next save keeps it."
                : "Party lineup saved for this city. To keep it in your save, turn on Save election data in the city in Options under Election Atlas.");
            Mod.Log.Info($"Saved this city's party lineup: {parties.Length} parties");
        });

        /// <summary>Use as default for new cities: the draft becomes the default lineup. This city's lineup and the draft are left as they are.</summary>
        private void SaveDefaultParties(int revision, string draft) => SubmitDraft(revision, draft, parties =>
        {
            var settings = Mod.Settings ?? throw new InvalidOperationException("Election Atlas settings are unavailable.");
            settings.SaveDefaultParties(parties);
            m_EditorMessage = "Default lineup saved. New cities and older saves start with these parties; cities that have their own keep theirs.";
            m_PartyEditor.Update();
            Mod.Log.Info($"Saved the default party lineup for new cities: {parties.Length} parties");
        });

        /// <summary>Validates an editor draft against the lineup it was edited from, then hands it to <paramref name="save"/>.</summary>
        private void SubmitDraft(int revision, string draft, Action<Party[]> save)
        {
            RefreshPartyEditor();
            try
            {
                if (revision != m_EditorRevision) throw new FormatException("The lineup changed. Review the current parties and try again.");
                save(PartyLineupSettings.ReadDraft(draft, m_EditorParties));
            }
            catch (FormatException ex)
            {
                m_EditorMessage = ex.Message;
                m_PartyEditor.Update();
            }
            catch (Exception ex)
            {
                Mod.Log.Error(ex, "Could not save the party lineup");
                m_EditorMessage = "Could not save the party lineup. Try again.";
                m_PartyEditor.Update();
            }
        }

        private void WritePartyEditor(IJsonWriter w)
        {
            w.TypeBegin("ElectionAtlas.PartyEditor");
            w.Prop("revision", m_EditorRevision);
            w.Prop("message", m_EditorMessage);
            w.Prop("minParties", PartyLineupSettings.MinParties);
            w.Prop("maxParties", PartyLineupSettings.MaxParties);
            w.Prop("maxNameLength", PartyLineupSettings.MaxNameLength);
            w.PartyList("parties", m_EditorParties);
            w.PartyList("twoPartyPreset", Setting.TwoPartyPreset);
            w.PartyList("fourPartyPreset", Setting.FourPartyPreset);
            w.TypeEnd();
        }
    }
}
